using System.Diagnostics;
using Soltex.Cooling.Board;
using Soltex.Cooling.Devices;
using Soltex.Cooling.Hid;
using Soltex.Cooling.Sensors;

namespace Soltex.Cooling;

/// <summary>Whether Soltex is driving a device, and how.</summary>
public enum ControlState
{
    /// <summary>The user hasn't turned control on; Soltex only reads.</summary>
    Off,
    /// <summary>Control is on, but another program sets the device, so Soltex only reads until it is turned off.</summary>
    Waiting,
    /// <summary>Soltex set the device to the user's curves.</summary>
    Following,
    /// <summary>A sensor failed or a pump stopped, so the device runs at 100%.</summary>
    FullSpeed,
    /// <summary>The device didn't take what Soltex sent.</summary>
    Failed
}

public sealed record KrakenReading(string Name, string Firmware, double? Coolant, int PumpRpm, int PumpDuty, int FanRpm, int FanDuty, ControlState State);

public sealed record FanReading(int Number, FanKind Kind, int Rpm, int Duty);

public sealed record FanControllerReading(string Name, string Firmware, IReadOnlyList<FanReading> Fans, ControlState State, double? SourceTemperature);

public enum ProblemSeverity { Caution, Critical }

/// <summary>Something the user should know, in plain words.</summary>
public sealed record CoolingProblem(ProblemSeverity Severity, string Message);

/// <summary>The cooling helper (motherboard headers and the processor temperature): whether it runs, and its reading.</summary>
public sealed record BoardView(HelperState State, BoardReading? Reading);

/// <summary>Everything the Cooling page shows, at one moment.</summary>
public sealed record CoolingSnapshot(
    DateTimeOffset At,
    KrakenReading? Kraken,
    FanControllerReading? FanController,
    GraphicsCardReading? GraphicsCard,
    IReadOnlyList<CoolingConflict> Conflicts,
    IReadOnlyList<CoolingProblem> Problems,
    bool Searched,
    BoardView? Board = null)
{
    public static CoolingSnapshot Empty { get; } = new(DateTimeOffset.MinValue, null, null, null, [], [], false);
}

/// <summary>
/// Drives the coolers. The Kraken gets its curves stored once (and again after it was unplugged, lost power or was
/// changed by something else); the case fans are followed live with hysteresis. Safety first: a coolant sensor that
/// fails or reads nonsense, or a stopped pump, sends everything to 100%; a case fan source that stays unavailable sends
/// the case fans to 100%; coolant at 50 °C sends the case fans to 100% too. When Soltex stops (or the case fan switch
/// is turned off) the case fans are left at <see cref="CoolingSettings.CaseFansWhenClosed"/>; the Kraken keeps its
/// stored curves on its own. While another program sets the coolers, nothing is written to them.
/// </summary>
public sealed class CoolingService : IAsyncDisposable
{
    private static readonly TimeSpan DiscoveryInterval = TimeSpan.FromSeconds(10);
    /// <summary>How often other programs are looked for: often while the page is open, rarely otherwise (it starts schtasks).</summary>
    private static readonly TimeSpan ConflictIntervalWatching = TimeSpan.FromSeconds(30), ConflictInterval = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan PumpStopLimit = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan FanStopLimit = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(4);
    private const int DriftTolerance = 3, DriftTicks = 3, MaximumRestores = 3;
    private static readonly TimeSpan RestoreWindow = TimeSpan.FromMinutes(10);

    private readonly IHidBus bus;
    private readonly IGraphicsCardSensor graphics;
    private readonly ICoolingConflicts conflicts;
    private readonly IBoardLink? board;
    private readonly TimeProvider time;
    private BoardConfig? boardSent;
    private HelperState boardState = HelperState.NotInstalled;
    private readonly SemaphoreSlim ticking = new(1, 1);
    private readonly SemaphoreSlim wake = new(0, 1);
    private readonly CancellationTokenSource stop = new();
    private readonly DutyFollower caseFollower = new();
    private readonly Queue<DateTimeOffset> restores = new();
    private CoolingSettings settings = CoolingSettings.Default;
    private volatile bool watching, krakenGaveUp;
    private bool krakenStarted, caseFansDriven;
    private KrakenCooler? kraken;
    private FanController? controller;
    private DateTimeOffset? lastDiscovery, lastConflictCheck, pumpStoppedSince, sourceGoodAt;
    private readonly DateTimeOffset?[] fanStoppedSince = new DateTimeOffset?[FanControllerProtocol.Channels];
    private double? lastSourceTemperature;
    private CoolingSource lastSource;
    private (byte[] Pump, byte[] Fans)? stored;
    private DateTimeOffset storedAt;
    private int driftCount;
    private int? caseDutyWritten;
    /// <summary>The controller looked for its fans since it was opened (done once, when Soltex starts driving it).</summary>
    private bool fansSearched;
    private int caseMismatchTicks;
    private ControlState krakenState, caseState;
    private string? krakenFailure, caseFailure;
    private IReadOnlyList<CoolingConflict> found = [];
    private Task? loop;

    private enum CoolingSource { Coolant, GraphicsCard }

    public CoolingService(IHidBus bus, IGraphicsCardSensor graphics, ICoolingConflicts conflicts, TimeProvider? time = null, IBoardLink? board = null)
    {
        this.bus = bus ?? throw new ArgumentNullException(nameof(bus));
        this.graphics = graphics ?? throw new ArgumentNullException(nameof(graphics));
        this.conflicts = conflicts ?? throw new ArgumentNullException(nameof(conflicts));
        this.time = time ?? TimeProvider.System;
        this.board = board;
    }

    /// <summary>Asks the next step to hand the helper its config again (after it was installed or restarted).</summary>
    public void RefreshBoard()
    {
        boardSent = null;
        Wake();
    }

    /// <summary>The latest readings.</summary>
    public CoolingSnapshot Snapshot { get; private set; } = CoolingSnapshot.Empty;

    /// <summary>Raised after every step, on a background thread.</summary>
    public event Action<CoolingSnapshot>? Changed;

    /// <summary>The settings Soltex follows from the next step on.</summary>
    public CoolingSettings Settings => Volatile.Read(ref settings);

    public void Apply(CoolingSettings next)
    {
        ArgumentNullException.ThrowIfNull(next);
        CoolingSettings normalized = next.Normalize();
        CoolingSettings previous = Interlocked.Exchange(ref settings, normalized);
        if (!Equals(previous, normalized)) krakenGaveUp = false;
        Wake();
    }

    /// <summary>True while the Cooling page is open.</summary>
    public bool Watching => watching;

    /// <summary>The Cooling page is open: read every second even when nothing is controlled.</summary>
    public void SetWatching(bool value)
    {
        watching = value;
        if (value) lastConflictCheck = null;
        Wake();
    }

    /// <summary>Starts the background loop (the real session only; tests call <see cref="StepAsync"/>).</summary>
    public void Start() => loop ??= Task.Run(LoopAsync);

    /// <summary>Turns a scheduled task off, then looks again.</summary>
    public async Task<string?> TurnOffAsync(CoolingConflict conflict)
    {
        string? problem = await Task.Run(() => conflicts.TurnOff(conflict)).ConfigureAwait(false);
        lastConflictCheck = null;
        Wake();
        return problem;
    }

    private void Wake()
    {
        try { if (wake.CurrentCount == 0) wake.Release(); }
        catch (SemaphoreFullException) { }
        catch (ObjectDisposedException) { }
    }

    private bool Active => watching || settings.ControlKraken || settings.ControlCaseFans || caseFansDriven || settings.ControlBoardFans || boardSent is { Enabled: true };

    private async Task LoopAsync()
    {
        while (!stop.IsCancellationRequested)
        {
            if (Active)
            {
                try { await StepAsync(stop.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    Trace.WriteLine("Cooling step failed: " + error.Message);
                }
            }
            else await CloseDevicesAsync().ConfigureAwait(false);
            TimeSpan pause = !Active ? Timeout.InfiniteTimeSpan : watching ? TimeSpan.FromSeconds(1) : TimeSpan.FromSeconds(2);
            try { await wake.WaitAsync(pause, stop.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>One step: find devices, read, decide, write, publish.</summary>
    public async Task StepAsync(CancellationToken cancellationToken)
    {
        await ticking.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            CoolingSettings current = Settings;
            DateTimeOffset now = time.GetUtcNow();
            // Conflicts first: a device found while another program sets it is opened read-only.
            if (lastConflictCheck is null || now - lastConflictCheck >= (watching ? ConflictIntervalWatching : ConflictInterval))
            {
                found = await Task.Run(conflicts.Find, cancellationToken).ConfigureAwait(false);
                lastConflictCheck = now;
            }
            await DiscoverAsync(current, now, cancellationToken).ConfigureAwait(false);
            bool blocked = found.Count > 0;
            GraphicsCardReading? card = graphics.Read();
            List<CoolingProblem> problems = [];

            KrakenReading? krakenReading = await StepKrakenAsync(current, blocked, now, problems, cancellationToken).ConfigureAwait(false);
            FanControllerReading? fans = await StepFansAsync(current, blocked, krakenReading, card, now, problems, cancellationToken).ConfigureAwait(false);
            BoardView? boardView = await StepBoardAsync(current, problems, cancellationToken).ConfigureAwait(false);

            Snapshot = new CoolingSnapshot(now, krakenReading, fans, card, found, problems, true, boardView);
        }
        finally { ticking.Release(); }
        Changed?.Invoke(Snapshot);
    }

    private async Task DiscoverAsync(CoolingSettings current, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (kraken is { Lost: true })
        {
            await kraken.DisposeAsync().ConfigureAwait(false);
            kraken = null;
        }
        if (controller is { Lost: true })
        {
            await controller.DisposeAsync().ConfigureAwait(false);
            controller = null;
        }
        if (kraken is not null && controller is not null) return;
        if (lastDiscovery is { } last && now - last < DiscoveryInterval) return;
        lastDiscovery = now;
        IReadOnlyList<HidDeviceInfo> devices = bus.Find(KrakenProtocol.VendorId);
        if (kraken is null && devices.FirstOrDefault(d => KrakenProtocol.Supports(d.VendorId, d.ProductId)) is { } k)
        {
            try
            {
                kraken = await KrakenCooler.OpenAsync(bus, k, time, cancellationToken).ConfigureAwait(false);
                krakenStarted = false;
                stored = null;
                driftCount = 0;
                krakenGaveUp = false;
                restores.Clear();
            }
            catch (IOException error) { Trace.WriteLine("The Kraken could not be opened: " + error.Message); }
        }
        if (controller is null && devices.FirstOrDefault(d => FanControllerProtocol.Supports(d.VendorId, d.ProductId)) is { } c)
        {
            try
            {
                controller = await FanController.OpenAsync(bus, c, current.ControlCaseFans && found.Count == 0, time, cancellationToken).ConfigureAwait(false);
                caseDutyWritten = null;
                fansSearched = false;
                caseFollower.Reset();
            }
            catch (IOException error) { Trace.WriteLine("The fan controller could not be opened: " + error.Message); }
        }
    }

    private async Task<KrakenReading?> StepKrakenAsync(CoolingSettings current, bool blocked, DateTimeOffset now, List<CoolingProblem> problems, CancellationToken cancellationToken)
    {
        if (kraken is not { } cooler) return null;
        try
        {
            // After a power loss the cooler reports nothing until it is started; start it before judging its sensor.
            if (current.ControlKraken && !blocked && !krakenStarted)
            {
                await cooler.StartReportingAsync(cancellationToken).ConfigureAwait(false);
                krakenStarted = true;
            }
            await cooler.RefreshAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (IOException) { }
        KrakenStatus? status = cooler.Fresh ? cooler.Status : null;
        double? coolant = status?.Coolant;

        bool pumpStopped = false;
        if (status is { } s && s.PumpRpm == 0)
        {
            pumpStoppedSince ??= now;
            pumpStopped = now - pumpStoppedSince >= PumpStopLimit;
        }
        else pumpStoppedSince = null;

        if (!current.ControlKraken || blocked)
        {
            krakenState = current.ControlKraken ? ControlState.Waiting : ControlState.Off;
            stored = null;
            krakenFailure = null;
        }
        else if (!cooler.Lost)
        {
            bool emergency = coolant is null || pumpStopped;
            (byte[] Pump, byte[] Fans) desired = emergency
                ? (Full(), Full())
                : (KrakenProtocol.StoredDuties(current.PumpCurve, CoolingLimits.PumpMinimum), KrakenProtocol.StoredDuties(current.RadiatorCurve, CoolingLimits.FanMinimum));
            bool store = stored is not { } have || !have.Pump.AsSpan().SequenceEqual(desired.Pump) || !have.Fans.AsSpan().SequenceEqual(desired.Fans);
            if (!store && !emergency && status is { } st && coolant is { } c && now - storedAt >= SettleTime && !krakenGaveUp)
            {
                bool drifted = !Near(st.PumpDuty, desired.Pump, c) || !Near(st.FanDuty, desired.Fans, c);
                driftCount = drifted ? driftCount + 1 : 0;
                if (driftCount >= DriftTicks)
                {
                    while (restores.Count > 0 && now - restores.Peek() > RestoreWindow) restores.Dequeue();
                    if (restores.Count >= MaximumRestores) krakenGaveUp = true;
                    else
                    {
                        restores.Enqueue(now);
                        store = true;
                    }
                    driftCount = 0;
                }
            }
            if (store)
            {
                try
                {
                    await cooler.StoreCurvesAsync(desired.Pump, desired.Fans, cancellationToken).ConfigureAwait(false);
                    stored = desired;
                    storedAt = now;
                    krakenFailure = null;
                }
                catch (IOException error) { krakenFailure = error.Message; }
            }
            krakenState = krakenFailure is not null || krakenGaveUp ? ControlState.Failed : emergency ? ControlState.FullSpeed : ControlState.Following;
        }

        if (status is not null && coolant is null)
            problems.Add(new(ProblemSeverity.Critical, current.ControlKraken && !blocked
                ? "The Kraken's coolant sensor isn't reading properly, so its pump and fans run at full speed."
                : "The Kraken's coolant sensor isn't reading properly."));
        else if (status is null && cooler.StatusCount > 0)
            problems.Add(new(ProblemSeverity.Critical, "The Kraken stopped reporting its status."));
        if (pumpStopped)
            problems.Add(new(ProblemSeverity.Critical, "The Kraken's pump isn't turning. Check its power cable; fans run at full speed while Soltex controls them."));
        if (krakenFailure is not null) problems.Add(new(ProblemSeverity.Caution, "The Kraken didn't take the new curves: " + krakenFailure));
        if (krakenGaveUp) problems.Add(new(ProblemSeverity.Caution, "Something else keeps changing the Kraken's speeds, so Soltex stopped setting them. Change a curve to try again."));

        KrakenStatus shown = status ?? cooler.Status ?? default;
        return new KrakenReading(KrakenCooler.Name, cooler.Firmware, coolant, shown.PumpRpm, shown.PumpDuty, shown.FanRpm, shown.FanDuty, krakenState);
    }

    private async Task<FanControllerReading?> StepFansAsync(CoolingSettings current, bool blocked, KrakenReading? krakenReading, GraphicsCardReading? card,
        DateTimeOffset now, List<CoolingProblem> problems, CancellationToken cancellationToken)
    {
        if (controller is not { } fans)
        {
            caseFansDriven = false;
            return null;
        }
        FanControllerStatus? status = fans.Fresh ? fans.Status : null;
        CoolingSource source = current.CaseSource == CurveSource.GraphicsCard ? CoolingSource.GraphicsCard : CoolingSource.Coolant;
        double? reading = source == CoolingSource.GraphicsCard ? card?.Temperature : krakenReading?.Coolant;
        if (source != lastSource) { lastSource = source; lastSourceTemperature = null; sourceGoodAt = null; }
        if (reading is { } r && CurveRange.For(current.CaseSource).IsSane(r))
        {
            lastSourceTemperature = r;
            sourceGoodAt = now;
        }
        // A source that misses a read or two keeps its last value; one that stays away counts as failed.
        double? temperature = sourceGoodAt is { } good && now - good < CoolingLimits.StaleAfter ? lastSourceTemperature : null;

        bool drive = current.ControlCaseFans && !blocked && !fans.Lost;
        if (drive && !fansSearched)
        {
            // A fan plugged into a free channel is only found when the controller looks again.
            try { await fans.FindFansAsync(cancellationToken).ConfigureAwait(false); }
            catch (IOException error) { caseFailure = error.Message; }
            fansSearched = true;
            caseDutyWritten = null;
            status = fans.Fresh ? fans.Status : null;
        }
        if (drive)
        {
            int duty = caseFollower.Next(temperature, current.CaseCurve, CurveRange.For(current.CaseSource), CoolingLimits.FanMinimum);
            bool full = temperature is null;
            if (krakenReading?.Coolant >= CurveRange.Coolant.FullSpeed || pumpStoppedSince is { } since && now - since >= PumpStopLimit)
            {
                duty = CoolingLimits.Maximum;
                full = true;
            }
            bool deviceDiffers = status is not null && Enumerable.Range(0, FanControllerProtocol.Channels)
                .Any(i => status.Kinds[i] != FanKind.None && status.Duty[i] != caseDutyWritten);
            caseMismatchTicks = deviceDiffers ? caseMismatchTicks + 1 : 0;
            if (caseDutyWritten != duty || caseMismatchTicks >= 2)
            {
                try
                {
                    await fans.SetDutiesAsync([duty, duty, duty], cancellationToken).ConfigureAwait(false);
                    caseDutyWritten = duty;
                    caseMismatchTicks = 0;
                    caseFailure = null;
                }
                catch (IOException error) { caseFailure = error.Message; }
            }
            caseFansDriven = true;
            caseState = caseFailure is not null ? ControlState.Failed : full ? ControlState.FullSpeed : ControlState.Following;
            if (temperature is null)
                problems.Add(new(ProblemSeverity.Caution, (source == CoolingSource.GraphicsCard ? "The graphics card temperature" : "The coolant temperature")
                    + " isn't available, so the case fans run at full speed."));
        }
        else
        {
            if (caseFansDriven && !fans.Lost) await LeaveCaseFansAsync(current, cancellationToken).ConfigureAwait(false);
            caseState = current.ControlCaseFans ? ControlState.Waiting : ControlState.Off;
        }
        if (caseFailure is not null) problems.Add(new(ProblemSeverity.Caution, "The fan controller didn't take the new speed: " + caseFailure));

        List<FanReading> readings = [];
        FanControllerStatus? shown = status ?? fans.Status;
        for (int i = 0; i < FanControllerProtocol.Channels; i++)
        {
            FanKind kind = shown?.Kinds[i] ?? FanKind.None;
            int rpm = shown?.Rpm[i] ?? 0, duty = shown?.Duty[i] ?? 0;
            readings.Add(new FanReading(i + 1, kind, rpm, duty));
            if (status is not null && kind != FanKind.None && rpm == 0 && duty >= CoolingLimits.FanMinimum)
            {
                fanStoppedSince[i] ??= now;
                if (now - fanStoppedSince[i] >= FanStopLimit)
                    problems.Add(new(ProblemSeverity.Caution, FormattableString.Invariant($"Case fan {i + 1} isn't turning.")));
            }
            else fanStoppedSince[i] = null;
        }
        if (status is null && fans.StatusCount > 0) problems.Add(new(ProblemSeverity.Caution, "The fan controller stopped reporting its fans."));
        return new FanControllerReading(FanController.Name, fans.Firmware, readings, caseState, temperature);
    }

    /// <summary>
    /// The motherboard headers live in the elevated helper, which runs their curve itself; Soltex hands it the config when
    /// it changes (or the helper came back) and reads its latest reading.
    /// </summary>
    private async Task<BoardView?> StepBoardAsync(CoolingSettings current, List<CoolingProblem> problems, CancellationToken cancellationToken)
    {
        if (board is null) return null;
        BoardConfig wanted = current.BoardConfig();
        if (!watching && !current.ControlBoardFans && boardSent is not { Enabled: true }) return new BoardView(boardState, null);
        BoardReading? reading = await board.ReadAsync(cancellationToken).ConfigureAwait(false);
        HelperState state = board.State;
        if (state == HelperState.Running && (boardState != HelperState.Running || !Equals(boardSent, wanted)))
        {
            if (await board.ConfigureAsync(wanted, cancellationToken).ConfigureAwait(false))
            {
                boardSent = wanted;
                reading = await board.ReadAsync(cancellationToken).ConfigureAwait(false) ?? reading;
            }
        }
        if (state != HelperState.Running) boardSent = null;
        boardState = board.State;
        if (reading is not null)
            foreach (string problem in reading.Problems)
                problems.Add(new(reading.FullSpeed ? ProblemSeverity.Critical : ProblemSeverity.Caution, problem));
        if (current.ControlBoardFans && boardState == HelperState.NotAnswering)
            problems.Add(new(ProblemSeverity.Caution, "The cooling helper isn't answering. When it stops, the motherboard fans go back to the BIOS curve."));
        return new BoardView(boardState, reading);
    }

    /// <summary>Leaves the case fans at the duty for when Soltex isn't driving them.</summary>
    private async Task LeaveCaseFansAsync(CoolingSettings current, CancellationToken cancellationToken)
    {
        if (controller is not { Lost: false } fans) return;
        int duty = Math.Clamp(current.CaseFansWhenClosed, CoolingLimits.FanMinimum, CoolingLimits.Maximum);
        try { await fans.SetDutiesAsync([duty, duty, duty], cancellationToken).ConfigureAwait(false); }
        catch (IOException error) { Trace.WriteLine("The case fans could not be left at their closed speed: " + error.Message); }
        caseFansDriven = false;
        caseDutyWritten = null;
        caseFollower.Reset();
    }

    private static byte[] Full() => Enumerable.Repeat((byte)CoolingLimits.Maximum, KrakenProtocol.CurvePoints).ToArray();

    /// <summary>True when a reported duty matches the stored curve near this coolant temperature (the cooler rounds on its own).</summary>
    private static bool Near(int duty, byte[] duties, double coolant)
    {
        int low = Math.Min(KrakenProtocol.StoredDutyAt(duties, coolant - 0.6), KrakenProtocol.StoredDutyAt(duties, coolant + 0.6));
        int high = Math.Max(KrakenProtocol.StoredDutyAt(duties, coolant - 0.6), KrakenProtocol.StoredDutyAt(duties, coolant + 0.6));
        return duty >= low - DriftTolerance && duty <= high + DriftTolerance;
    }

    private async Task CloseDevicesAsync()
    {
        if (kraken is not null) await kraken.DisposeAsync().ConfigureAwait(false);
        if (controller is not null) await controller.DisposeAsync().ConfigureAwait(false);
        kraken = null;
        controller = null;
        lastDiscovery = null;
    }

    /// <summary>Stops the loop, leaves the case fans at their closed speed (when Soltex drove them) and closes the devices.</summary>
    public async Task StopAsync()
    {
        if (stop.IsCancellationRequested) return;
        await stop.CancelAsync().ConfigureAwait(false);
        if (loop is not null)
        {
            try { await loop.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false); }
            catch (TimeoutException) { }
        }
        await ticking.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        try
        {
            using CancellationTokenSource limit = new(TimeSpan.FromSeconds(5));
            if (caseFansDriven) await LeaveCaseFansAsync(Settings, limit.Token).ConfigureAwait(false);
            await CloseDevicesAsync().ConfigureAwait(false);
        }
        finally { ticking.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        graphics.Dispose();
        stop.Dispose();
        wake.Dispose();
        ticking.Dispose();
    }
}
