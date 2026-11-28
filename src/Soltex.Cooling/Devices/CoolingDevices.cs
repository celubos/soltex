using System.Diagnostics;
using Soltex.Cooling.Hid;

namespace Soltex.Cooling.Devices;

/// <summary>
/// An open cooling device: one reader keeps the latest report, writes go out one at a time. When the device goes
/// away (unplugged, asleep) <see cref="Lost"/> turns true and the owner opens it again later.
/// </summary>
public abstract class HidCoolingDevice : IAsyncDisposable
{
    private readonly CancellationTokenSource stop = new();
    private readonly SemaphoreSlim writing = new(1, 1);
    private readonly TimeProvider time;
    private Task? reader;
    private int disposed, statusCount;
    private long lastStatusTicks = -1;

    protected HidCoolingDevice(IHidChannel channel, TimeProvider time)
    {
        Channel = channel ?? throw new ArgumentNullException(nameof(channel));
        this.time = time ?? TimeProvider.System;
    }

    protected IHidChannel Channel { get; }
    public HidDeviceInfo Info => Channel.Device;

    /// <summary>Firmware as the device reports it in its USB release number (2.0, 1.7…).</summary>
    public string Firmware => FormattableString.Invariant($"{Info.Release >> 8}.{Info.Release & 0xFF}");

    /// <summary>True once the device stopped answering; it must be opened again.</summary>
    public bool Lost { get; private set; }

    /// <summary>How many status reports have arrived.</summary>
    public int StatusCount => Volatile.Read(ref statusCount);

    /// <summary>When the last status arrived, or null before the first one.</summary>
    public DateTimeOffset? LastStatusAt => Interlocked.Read(ref lastStatusTicks) is var ticks and >= 0 ? new DateTimeOffset(ticks, TimeSpan.Zero) : null;

    /// <summary>True when the last status is recent enough to act on.</summary>
    public bool Fresh => !Lost && LastStatusAt is { } at && Now - at < CoolingLimits.StaleAfter;

    protected DateTimeOffset Now => time.GetUtcNow();

    protected void Start() => reader = Task.Run(ReadLoopAsync);

    private async Task ReadLoopAsync()
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                byte[]? report = await Channel.ReadAsync(TimeSpan.FromSeconds(1), stop.Token).ConfigureAwait(false);
                if (report is null || !OnReport(report)) continue;
                Interlocked.Exchange(ref lastStatusTicks, Now.UtcTicks);
                Interlocked.Increment(ref statusCount);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception error) when (error is IOException or ObjectDisposedException or UnauthorizedAccessException)
            {
                Lost = true;
                break;
            }
        }
    }

    /// <summary>Handles one report; returns true when it was a status report.</summary>
    protected abstract bool OnReport(byte[] report);

    protected async Task WriteAsync(byte[] report, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(disposed != 0, this);
        await writing.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { await Channel.WriteAsync(report, cancellationToken).ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or ObjectDisposedException or UnauthorizedAccessException)
        {
            Lost = true;
            throw new IOException("The device stopped answering.", error);
        }
        finally { writing.Release(); }
    }

    /// <summary>Waits (in real time) until more than <paramref name="afterCount"/> status reports have arrived.</summary>
    protected async Task<bool> WaitForStatusAsync(int afterCount, TimeSpan timeout, CancellationToken cancellationToken)
    {
        Stopwatch waited = Stopwatch.StartNew();
        while (StatusCount <= afterCount && !Lost && waited.Elapsed < timeout)
            await Task.Delay(TimeSpan.FromMilliseconds(25), cancellationToken).ConfigureAwait(false);
        return StatusCount > afterCount;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        await stop.CancelAsync().ConfigureAwait(false);
        if (reader is not null)
        {
            try { await reader.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); }
            catch (TimeoutException) { }
        }
        Channel.Dispose();
        stop.Dispose();
        writing.Dispose();
        GC.SuppressFinalize(this);
    }
}

/// <summary>
/// The Kraken 2023: reads coolant, pump and radiator fan status, and stores curves in the cooler. It stores curves
/// rather than following the temperature from here, so the cooler keeps them when Soltex is closed or stops.
/// </summary>
public sealed class KrakenCooler : HidCoolingDevice
{
    private KrakenStatus status;
    private readonly Lock gate = new();

    private KrakenCooler(IHidChannel channel, TimeProvider time) : base(channel, time) { }

    public static string Name => "NZXT Kraken 2023";

    public KrakenStatus? Status
    {
        get { lock (gate) return StatusCount == 0 ? null : status; }
    }

    /// <summary>
    /// Opens the cooler and waits for its first status. It asks for status when none is reported (asking changes
    /// nothing on the cooler, so it is allowed while another program controls it).
    /// </summary>
    public static async Task<KrakenCooler> OpenAsync(IHidBus bus, HidDeviceInfo info, TimeProvider? time, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(bus);
        KrakenCooler cooler = new(bus.Open(info), time ?? TimeProvider.System);
        cooler.Start();
        try
        {
            // A cooler set up since it last had power reports by itself; ask only when it doesn't.
            if (!await cooler.WaitForStatusAsync(0, TimeSpan.FromSeconds(1.2), cancellationToken).ConfigureAwait(false))
                await cooler.AskAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await cooler.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        return cooler;
    }

    protected override bool OnReport(byte[] report)
    {
        if (!KrakenProtocol.TryParseStatus(report, out KrakenStatus parsed)) return false;
        lock (gate) status = parsed;
        return true;
    }

    /// <summary>Asks for a status when the last one is more than a second and a half old.</summary>
    public async Task RefreshAsync(CancellationToken cancellationToken)
    {
        if (LastStatusAt is { } at && Now - at < TimeSpan.FromSeconds(1.5)) return;
        await AskAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task AskAsync(CancellationToken cancellationToken)
    {
        int seen = StatusCount;
        await WriteAsync(KrakenProtocol.StatusRequest(), cancellationToken).ConfigureAwait(false);
        await WaitForStatusAsync(seen, TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Makes the cooler report its status every half second (needed after it lost power).</summary>
    public async Task StartReportingAsync(CancellationToken cancellationToken)
    {
        await WriteAsync(KrakenProtocol.StartReporting(), cancellationToken).ConfigureAwait(false);
        await WriteAsync(KrakenProtocol.FinishStart(), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Stores the pump and fan curves (40 duties each, see <see cref="KrakenProtocol.StoredDuties"/>), with a pause
    /// between them: the cooler can drop changes that arrive together.
    /// </summary>
    public async Task StoreCurvesAsync(byte[] pump, byte[] fans, CancellationToken cancellationToken)
    {
        byte[] pumpReport = KrakenProtocol.CurveReport(KrakenChannel.Pump, pump);
        byte[] fanReport = KrakenProtocol.CurveReport(KrakenChannel.Fans, fans);
        await WriteAsync(pumpReport, cancellationToken).ConfigureAwait(false);
        await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken).ConfigureAwait(false);
        await WriteAsync(fanReport, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>The NZXT RGB &amp; Fan Controller: three fan channels at fixed duties.</summary>
public sealed class FanController : HidCoolingDevice
{
    private FanControllerStatus? status;
    private readonly Lock gate = new();

    private FanController(IHidChannel channel, TimeProvider time) : base(channel, time) { }

    public static string Name => "NZXT RGB & Fan Controller";

    public FanControllerStatus? Status
    {
        get { lock (gate) return status; }
    }

    /// <summary>
    /// Opens the controller and waits for its first speed report. When it reports nothing (it lost power since anything
    /// set it up) and <paramref name="mayWrite"/>, it is asked to report every second; failing that, to look for its
    /// fans, which resets their duties until Soltex sets them.
    /// </summary>
    public static async Task<FanController> OpenAsync(IHidBus bus, HidDeviceInfo info, bool mayWrite, TimeProvider? time, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(bus);
        FanController controller = new(bus.Open(info), time ?? TimeProvider.System);
        controller.Start();
        try
        {
            if (!await controller.WaitForStatusAsync(0, TimeSpan.FromSeconds(2.5), cancellationToken).ConfigureAwait(false) && mayWrite)
            {
                await controller.WriteAsync(FanControllerProtocol.ReportEverySecond(), cancellationToken).ConfigureAwait(false);
                if (!await controller.WaitForStatusAsync(0, TimeSpan.FromSeconds(2.5), cancellationToken).ConfigureAwait(false))
                {
                    await controller.WriteAsync(FanControllerProtocol.FindFans(), cancellationToken).ConfigureAwait(false);
                    await controller.WriteAsync(FanControllerProtocol.ReportEverySecond(), cancellationToken).ConfigureAwait(false);
                    await controller.WaitForStatusAsync(0, TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch
        {
            await controller.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        return controller;
    }

    protected override bool OnReport(byte[] report)
    {
        if (!FanControllerProtocol.TryParseStatus(report, out FanControllerStatus? parsed) || parsed is null) return false;
        lock (gate) status = parsed;
        return true;
    }

    /// <summary>
    /// Asks the controller to look for its fans again, so a fan plugged in since it last had power is found. This resets
    /// its duties for a moment; the caller sets them right after.
    /// </summary>
    public async Task FindFansAsync(CancellationToken cancellationToken)
    {
        int seen = StatusCount;
        await WriteAsync(FanControllerProtocol.FindFans(), cancellationToken).ConfigureAwait(false);
        await WriteAsync(FanControllerProtocol.ReportEverySecond(), cancellationToken).ConfigureAwait(false);
        await WaitForStatusAsync(seen, TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Sets all three channels (see <see cref="FanControllerProtocol.SetDuties"/>).</summary>
    public Task SetDutiesAsync(IReadOnlyList<int> duties, CancellationToken cancellationToken) =>
        WriteAsync(FanControllerProtocol.SetDuties(duties), cancellationToken);
}
