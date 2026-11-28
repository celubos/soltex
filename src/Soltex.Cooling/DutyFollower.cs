namespace Soltex.Cooling;

/// <summary>
/// Turns a temperature into a duty for a channel Soltex drives live (the case fans), with hysteresis: the duty rises
/// as soon as the curve asks for more, but falls only once the temperature is <see cref="CurveRange.Hysteresis"/>
/// degrees below where the curve would ask for the current duty, and then a little at a time, so the fans don't hunt
/// up and down around one temperature. A missing or nonsense temperature gives 100%.
/// </summary>
public sealed class DutyFollower
{
    /// <summary>The most the duty drops in one step (percent).</summary>
    public const int MaximumDropPerStep = 2;

    private double? duty;

    /// <summary>The duty last returned, or null before the first step.</summary>
    public int? Current => duty is { } value ? (int)Math.Ceiling(value - 1e-9) : null;

    public int Next(double? temperature, FanCurve curve, CurveRange range, int minimumDuty)
    {
        ArgumentNullException.ThrowIfNull(curve);
        ArgumentNullException.ThrowIfNull(range);
        if (temperature is not { } t || !range.IsSane(t))
        {
            duty = CoolingLimits.Maximum;
            return CoolingLimits.Maximum;
        }
        FanCurve safe = curve.Sanitize(minimumDuty, range);
        double up = safe.DutyAt(t);
        double down = safe.DutyAt(t + range.Hysteresis);
        if (duty is not { } current || up > current) duty = up;
        else if (down < current) duty = Math.Max(down, current - MaximumDropPerStep);
        duty = Math.Clamp(duty.Value, minimumDuty, CoolingLimits.Maximum);
        return Current!.Value;
    }

    /// <summary>Forgets the last duty (after Soltex set the fans some other way).</summary>
    public void Reset() => duty = null;
}
