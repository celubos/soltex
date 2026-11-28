namespace Soltex.Cooling.Board;

/// <summary>One motherboard fan header. <paramref name="Duty"/> is null when the board doesn't report it.</summary>
public sealed record BoardHeader(string Id, string Name, int Rpm, int? Duty, bool Controllable, bool IsPump, bool Managed);

/// <summary>What the cooling helper reads from the motherboard and the processor.</summary>
public sealed record BoardSample(string Board, string? Chip, double? CpuTemperature, IReadOnlyList<BoardHeader> Headers);

/// <summary>What the cooling helper reports to Soltex: the latest reading, whether it follows a curve, and its version.</summary>
public sealed record BoardReading(BoardSample Sample, bool Following, bool FullSpeed, string HelperVersion, IReadOnlyList<string> Problems);

/// <summary>
/// What Soltex asks the helper to do. With <see cref="Enabled"/> off, every header is left to the board (the BIOS curve).
/// <see cref="Headers"/> names the headers to drive; empty means every controllable header that has a fan turning, and
/// with <see cref="IncludeSilent"/> every controllable header, for fans on a hub that doesn't report their speed.
/// </summary>
public sealed record BoardConfig(bool Enabled, FanCurve Curve, IReadOnlyList<string> Headers, bool IncludeSilent = false)
{
    public static BoardConfig Off { get; } = new(false, CoolingPresets.For(CoolingPreset.Quiet, CoolingTarget.BoardFans, CurveSource.Processor), []);

    /// <summary>A config read from a file or a pipe, made valid: a safe curve for the processor range, sane header ids.</summary>
    public BoardConfig Normalize() => this with
    {
        Curve = (Curve ?? Off.Curve).Sanitize(CoolingLimits.FanMinimum, CurveRange.Processor),
        Headers = [.. (Headers ?? []).Where(h => !string.IsNullOrWhiteSpace(h) && h.Length <= 200).Distinct(StringComparer.Ordinal).Take(32)]
    };

    public bool Equals(BoardConfig? other) =>
        other is not null && Enabled == other.Enabled && IncludeSilent == other.IncludeSilent && Equals(Curve, other.Curve)
        && (Headers ?? []).SequenceEqual(other.Headers ?? []);

    public override int GetHashCode() => HashCode.Combine(Enabled, IncludeSilent, Curve, (Headers ?? []).Count);
}

/// <summary>The motherboard and processor, as the elevated helper sees them (LibreHardwareMonitor in the real helper, a fake in tests).</summary>
public interface IBoardHardware : IDisposable
{
    /// <summary>Reads every sensor now.</summary>
    BoardSample Read();

    /// <summary>Drives a header at a fixed duty (percent).</summary>
    void SetDuty(string id, int duty);

    /// <summary>Gives a header back to the board's own (BIOS) control.</summary>
    void SetAuto(string id);
}

/// <summary>
/// The helper's control loop for the motherboard headers, run every two seconds. It follows one curve on the processor
/// temperature (averaged over the last three readings, with the processor range's hysteresis), never below 25% (30% for a
/// header named as a pump), and at 100% when the temperature is missing or nonsense for ten seconds. Headers it stops
/// driving, and every header when it stops, go back to the board's own control.
/// </summary>
public sealed class BoardController : IDisposable
{
    private readonly IBoardHardware hardware;
    private readonly TimeProvider time;
    private readonly Lock gate = new();
    private readonly DutyFollower follower = new();
    private readonly Queue<double> recent = new();
    private readonly Dictionary<string, int> written = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> stoppedSince = new(StringComparer.Ordinal);
    private BoardConfig config = BoardConfig.Off;
    private DateTimeOffset? goodAt;
    private BoardReading reading;
    private bool disposed;

    public BoardController(IBoardHardware hardware, string version, TimeProvider? time = null)
    {
        this.hardware = hardware ?? throw new ArgumentNullException(nameof(hardware));
        this.time = time ?? TimeProvider.System;
        Version = version;
        reading = new BoardReading(new BoardSample("", null, null, []), false, false, version, []);
    }

    public string Version { get; }

    public BoardConfig Config
    {
        get { lock (gate) return config; }
    }

    /// <summary>The latest reading; reads never touch the hardware (the loop does).</summary>
    public BoardReading Reading
    {
        get { lock (gate) return reading; }
    }

    public void Configure(BoardConfig next)
    {
        ArgumentNullException.ThrowIfNull(next);
        lock (gate) config = next.Normalize();
    }

    /// <summary>One step: read, decide, write.</summary>
    public void Step()
    {
        lock (gate)
        {
            if (disposed) return;
            DateTimeOffset now = time.GetUtcNow();
            BoardSample sample = hardware.Read();
            double? temperature = Smoothed(sample.CpuTemperature, now);
            List<string> problems = [];
            bool full = false;
            HashSet<string> drive = new(StringComparer.Ordinal);
            if (config.Enabled)
            {
                IEnumerable<BoardHeader> candidates = sample.Headers.Where(h => h.Controllable);
                candidates = config.Headers.Count > 0 ? candidates.Where(h => config.Headers.Contains(h.Id))
                    : config.IncludeSilent ? candidates
                    : candidates.Where(h => h.Rpm > 0 || written.ContainsKey(h.Id));
                foreach (BoardHeader header in candidates) drive.Add(header.Id);
                int duty = follower.Next(temperature, config.Curve, CurveRange.Processor, CoolingLimits.FanMinimum);
                full = temperature is null;
                if (full) problems.Add("The processor temperature isn't available, so the motherboard fans run at full speed.");
                foreach (BoardHeader header in sample.Headers.Where(h => drive.Contains(h.Id)))
                {
                    int target = Math.Max(duty, header.IsPump ? CoolingLimits.PumpMinimum : CoolingLimits.FanMinimum);
                    if (written.TryGetValue(header.Id, out int last) && last == target && header.Duty is { } reported && Math.Abs(reported - target) <= 2) continue;
                    hardware.SetDuty(header.Id, target);
                    written[header.Id] = target;
                }
            }
            else follower.Reset();
            foreach (string id in written.Keys.Where(id => !drive.Contains(id)).ToArray())
            {
                hardware.SetAuto(id);
                written.Remove(id);
            }
            foreach (BoardHeader header in sample.Headers)
            {
                if (written.ContainsKey(header.Id) && header.Rpm == 0 && !config.IncludeSilent)
                {
                    if (!stoppedSince.TryGetValue(header.Id, out DateTimeOffset since)) stoppedSince[header.Id] = since = now;
                    if (now - since >= TimeSpan.FromSeconds(10)) problems.Add(header.Name + " isn't turning.");
                }
                else stoppedSince.Remove(header.Id);
            }
            BoardSample shown = sample with { CpuTemperature = sample.CpuTemperature, Headers = [.. sample.Headers.Select(h => h with { Managed = written.ContainsKey(h.Id) })] };
            reading = new BoardReading(shown, config.Enabled && drive.Count > 0, full && drive.Count > 0, Version, problems);
        }
    }

    /// <summary>The processor temperature averaged over the last three sane readings; null once none came for ten seconds.</summary>
    private double? Smoothed(double? value, DateTimeOffset now)
    {
        if (value is { } v && CurveRange.Processor.IsSane(v))
        {
            recent.Enqueue(v);
            while (recent.Count > 3) recent.Dequeue();
            goodAt = now;
        }
        if (goodAt is not { } at || now - at >= CoolingLimits.StaleAfter)
        {
            recent.Clear();
            return null;
        }
        return recent.Count == 0 ? null : recent.Average();
    }

    /// <summary>Gives every header this controller drove back to the board.</summary>
    public void ReleaseAll()
    {
        lock (gate)
        {
            foreach (string id in written.Keys.ToArray())
            {
                try { hardware.SetAuto(id); }
                catch (Exception error) when (error is not OutOfMemoryException) { System.Diagnostics.Trace.WriteLine("A header could not be given back: " + error.Message); }
            }
            written.Clear();
        }
    }

    public void Dispose()
    {
        ReleaseAll();
        lock (gate) disposed = true;
    }
}
