namespace Soltex.Cooling;

/// <summary>The hard limits every duty Soltex sends must respect, whatever a curve or preset says.</summary>
public static class CoolingLimits
{
    /// <summary>
    /// The pump never runs slower than this (percent). The Kraken itself accepts 20%; 30% keeps it quiet at light load,
    /// and every curve brings it back up as the coolant warms.
    /// </summary>
    public const int PumpMinimum = 30;
    /// <summary>Fans never run slower than this (percent); below it some fans stall.</summary>
    public const int FanMinimum = 25;
    public const int Maximum = 100;
    /// <summary>The duty case fans get when Soltex stops driving them (it quits or the switch is turned off).</summary>
    public const int CaseFansWhenClosedDefault = 40;
    /// <summary>A reading older than this counts as a failed sensor.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(10);
}

/// <summary>What a curve's temperature axis measures, with the range and safety points that go with it.</summary>
public enum CurveSource { Coolant, GraphicsCard, Processor }

/// <summary>The temperature range a curve can use, where everything runs at 100%, and how far it must cool before slowing down.</summary>
public sealed record CurveRange(int Lowest, int Highest, int FullSpeed, double Hysteresis, double SaneLowest, double SaneHighest)
{
    /// <summary>
    /// Coolant: the Kraken stores 20–59 °C and forces its pump to 100% at 60 °C; Soltex runs everything at 100% from
    /// 50 °C. Readings below 5 or above 70 °C are nonsense for a liquid loop.
    /// </summary>
    public static readonly CurveRange Coolant = new(20, 60, 50, 2, 5, 70);

    /// <summary>Graphics card: 100% for the case fans from 85 °C.</summary>
    public static readonly CurveRange GraphicsCard = new(20, 100, 85, 4, 5, 120);

    /// <summary>Processor (package temperature, read by the cooling helper): 100% for the motherboard fans from 90 °C.</summary>
    public static readonly CurveRange Processor = new(20, 100, 90, 5, 5, 115);

    public static CurveRange For(CurveSource source) => source switch
    {
        CurveSource.GraphicsCard => GraphicsCard,
        CurveSource.Processor => Processor,
        _ => Coolant
    };

    /// <summary>True when a reading can be trusted.</summary>
    public bool IsSane(double value) => double.IsFinite(value) && value >= SaneLowest && value <= SaneHighest;
}

/// <summary>One point of a curve: at <paramref name="Temperature"/> °C, run at <paramref name="Duty"/> percent.</summary>
public sealed record CurvePoint(int Temperature, int Duty);

/// <summary>
/// Temperature to duty, straight lines between points, flat beyond the ends. Compared by its points, so two curves with
/// the same points are equal.
/// </summary>
public sealed record FanCurve(IReadOnlyList<CurvePoint> Points)
{
    public const int MinimumPoints = 2, MaximumPoints = 8;

    /// <summary>The duty at <paramref name="temperature"/>; the last point's duty above the curve, the first's below it.</summary>
    public double DutyAt(double temperature)
    {
        IReadOnlyList<CurvePoint> points = Points;
        if (points.Count == 0) return CoolingLimits.Maximum;
        if (double.IsNaN(temperature)) return CoolingLimits.Maximum;
        if (temperature <= points[0].Temperature) return points[0].Duty;
        for (int i = 1; i < points.Count; i++)
        {
            CurvePoint a = points[i - 1], b = points[i];
            if (temperature > b.Temperature) continue;
            if (b.Temperature == a.Temperature) return b.Duty;
            return a.Duty + (b.Duty - a.Duty) * (temperature - a.Temperature) / (b.Temperature - a.Temperature);
        }
        return points[^1].Duty;
    }

    /// <summary>
    /// A curve that is safe to send: points inside the range, duties between <paramref name="minimumDuty"/> and 100,
    /// sorted, never lower at a higher temperature, and 100% from the range's full-speed point. A curve with too few
    /// points becomes flat 100%.
    /// </summary>
    public FanCurve Sanitize(int minimumDuty, CurveRange range)
    {
        ArgumentNullException.ThrowIfNull(range);
        int floor = Math.Clamp(minimumDuty, 0, CoolingLimits.Maximum);
        SortedDictionary<int, int> byTemperature = [];
        foreach (CurvePoint? point in Points ?? [])
        {
            if (point is null) continue;
            int temperature = Math.Clamp(point.Temperature, range.Lowest, range.Highest);
            byTemperature[temperature] = Math.Clamp(point.Duty, floor, CoolingLimits.Maximum);
        }
        List<CurvePoint> points = [];
        int highest = floor;
        foreach ((int temperature, int duty) in byTemperature)
        {
            if (temperature > range.FullSpeed) break;
            highest = Math.Max(highest, temperature >= range.FullSpeed ? CoolingLimits.Maximum : duty);
            points.Add(new CurvePoint(temperature, highest));
        }
        if (points.Count > MaximumPoints - 1) points = [.. points.Take(MaximumPoints - 1)];
        if (points.Count == 0) return Flat(CoolingLimits.Maximum, range);
        if (points[^1].Temperature < range.FullSpeed) points.Add(new CurvePoint(range.FullSpeed, CoolingLimits.Maximum));
        else points[^1] = new CurvePoint(range.FullSpeed, CoolingLimits.Maximum);
        return new FanCurve(points);
    }

    /// <summary>The same duty everywhere below the full-speed point, then 100%.</summary>
    public static FanCurve Flat(int duty, CurveRange range)
    {
        ArgumentNullException.ThrowIfNull(range);
        if (duty >= CoolingLimits.Maximum) return new FanCurve([new CurvePoint(range.Lowest, CoolingLimits.Maximum), new CurvePoint(range.FullSpeed, CoolingLimits.Maximum)]);
        return new FanCurve([new CurvePoint(range.Lowest, duty), new CurvePoint(range.FullSpeed - 1, duty), new CurvePoint(range.FullSpeed, CoolingLimits.Maximum)]);
    }

    public bool Equals(FanCurve? other) =>
        other is not null && (ReferenceEquals(this, other) || (Points ?? []).SequenceEqual(other.Points ?? []));

    public override int GetHashCode()
    {
        HashCode hash = new();
        foreach (CurvePoint point in Points ?? []) hash.Add(point);
        return hash.ToHashCode();
    }

    /// <summary>"20 °C 25%, 35 °C 45%…", for logs and screen readers.</summary>
    public override string ToString() =>
        string.Join(", ", (Points ?? []).Select(p => FormattableString.Invariant($"{p.Temperature} °C {p.Duty}%")));
}
