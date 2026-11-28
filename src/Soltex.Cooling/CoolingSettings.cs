namespace Soltex.Cooling;

public enum CoolingPreset { Quiet, Balanced, Performance, Custom }

/// <summary>The things a curve can drive.</summary>
public enum CoolingTarget { Pump, RadiatorFans, CaseFans, BoardFans }

/// <summary>
/// What the user chose on the Cooling page. Control is off until the user turns it on; with it off Soltex only reads
/// the devices (and only while the page is open).
/// </summary>
public sealed record CoolingSettings
{
    /// <summary>Soltex stores the pump and radiator fan curves in the Kraken.</summary>
    public bool ControlKraken { get; init; }
    /// <summary>Soltex drives the case fans on the fan controller.</summary>
    public bool ControlCaseFans { get; init; }
    public CoolingPreset Preset { get; init; } = CoolingPreset.Quiet;
    public FanCurve PumpCurve { get; init; } = CoolingPresets.For(CoolingPreset.Quiet, CoolingTarget.Pump, CurveSource.Coolant);
    public FanCurve RadiatorCurve { get; init; } = CoolingPresets.For(CoolingPreset.Quiet, CoolingTarget.RadiatorFans, CurveSource.Coolant);
    public FanCurve CaseCurve { get; init; } = CoolingPresets.For(CoolingPreset.Quiet, CoolingTarget.CaseFans, CurveSource.Coolant);
    /// <summary>The cooling helper drives the motherboard's fan headers from the processor temperature.</summary>
    public bool ControlBoardFans { get; init; }
    public FanCurve BoardCurve { get; init; } = CoolingPresets.For(CoolingPreset.Quiet, CoolingTarget.BoardFans, CurveSource.Processor);
    /// <summary>The helper also drives headers that report no speed (fans on a hub that doesn't report theirs).</summary>
    public bool BoardIncludeSilent { get; init; }
    /// <summary>The temperature the case fans follow.</summary>
    public CurveSource CaseSource { get; init; } = CurveSource.Coolant;
    /// <summary>The case fans' duty when Soltex stops driving them.</summary>
    public int CaseFansWhenClosed { get; init; } = CoolingLimits.CaseFansWhenClosedDefault;

    public static CoolingSettings Default { get; } = new();

    /// <summary>What the cooling helper is asked to do.</summary>
    public Board.BoardConfig BoardConfig() => new(ControlBoardFans, SafeCurve(CoolingTarget.BoardFans), [], BoardIncludeSilent);

    /// <summary>The curve that drives <paramref name="target"/>, before safety limits.</summary>
    public FanCurve CurveFor(CoolingTarget target) => target switch
    {
        CoolingTarget.Pump => PumpCurve,
        CoolingTarget.RadiatorFans => RadiatorCurve,
        CoolingTarget.BoardFans => BoardCurve,
        _ => CaseCurve
    };

    public CurveSource SourceFor(CoolingTarget target) => target switch
    {
        CoolingTarget.CaseFans => CaseSource,
        CoolingTarget.BoardFans => CurveSource.Processor,
        _ => CurveSource.Coolant
    };

    public static int MinimumFor(CoolingTarget target) => target == CoolingTarget.Pump ? CoolingLimits.PumpMinimum : CoolingLimits.FanMinimum;

    /// <summary>The curve for <paramref name="target"/> with every safety limit applied: what Soltex actually sends.</summary>
    public FanCurve SafeCurve(CoolingTarget target) =>
        (CurveFor(target) ?? CoolingPresets.For(CoolingPreset.Quiet, target, SourceFor(target))).Sanitize(MinimumFor(target), CurveRange.For(SourceFor(target)));

    /// <summary>All three curves from a preset (the case fan curve for the current source).</summary>
    public CoolingSettings WithPreset(CoolingPreset preset)
    {
        if (preset == CoolingPreset.Custom) return this with { Preset = CoolingPreset.Custom };
        return this with
        {
            Preset = preset,
            PumpCurve = CoolingPresets.For(preset, CoolingTarget.Pump, CurveSource.Coolant),
            RadiatorCurve = CoolingPresets.For(preset, CoolingTarget.RadiatorFans, CurveSource.Coolant),
            CaseCurve = CoolingPresets.For(preset, CoolingTarget.CaseFans, CaseSource),
            BoardCurve = CoolingPresets.For(preset, CoolingTarget.BoardFans, CurveSource.Processor)
        };
    }

    /// <summary>A new source for the case fans; their curve becomes the preset's curve for it (or Quiet's, when custom).</summary>
    public CoolingSettings WithCaseSource(CurveSource source) => this with
    {
        CaseSource = source,
        CaseCurve = CoolingPresets.For(Preset == CoolingPreset.Custom ? CoolingPreset.Quiet : Preset, CoolingTarget.CaseFans, source)
    };

    /// <summary>One curve edited by hand; the preset becomes Custom.</summary>
    public CoolingSettings WithCurve(CoolingTarget target, FanCurve curve)
    {
        ArgumentNullException.ThrowIfNull(curve);
        FanCurve safe = curve.Sanitize(MinimumFor(target), CurveRange.For(SourceFor(target)));
        return target switch
        {
            CoolingTarget.Pump => this with { PumpCurve = safe, Preset = CoolingPreset.Custom },
            CoolingTarget.RadiatorFans => this with { RadiatorCurve = safe, Preset = CoolingPreset.Custom },
            CoolingTarget.BoardFans => this with { BoardCurve = safe, Preset = CoolingPreset.Custom },
            _ => this with { CaseCurve = safe, Preset = CoolingPreset.Custom }
        };
    }

    /// <summary>
    /// Quiet's curves in 1.4.0. A curve still exactly like one of them was never edited, so it moves to today's Quiet
    /// curve (quieter at light load) instead of keeping the old one.
    /// </summary>
    private static readonly (CoolingTarget Target, CurveSource Source, (int, int)[] Points)[] QuietIn140 =
    [
        (CoolingTarget.Pump, CurveSource.Coolant, [(20, 50), (33, 50), (37, 60), (41, 75), (45, 90), (50, 100)]),
        (CoolingTarget.RadiatorFans, CurveSource.Coolant, [(20, 25), (31, 25), (35, 35), (39, 55), (43, 75), (47, 90), (50, 100)]),
        (CoolingTarget.CaseFans, CurveSource.Coolant, [(20, 25), (32, 25), (36, 35), (40, 55), (45, 80), (50, 100)])
    ];

    private static FanCurve Current(CoolingTarget target, FanCurve? curve, CurveSource source)
    {
        if (curve?.Points is not { } points) return CoolingPresets.For(CoolingPreset.Quiet, target, source);
        foreach ((CoolingTarget t, CurveSource s, (int, int)[] old) in QuietIn140)
            if (t == target && s == source && points.Select(p => (p.Temperature, p.Duty)).SequenceEqual(old))
                return CoolingPresets.For(CoolingPreset.Quiet, target, source);
        return curve;
    }

    /// <summary>Settings read from a file, made valid: known enums, safe curves, a closed duty inside the limits.</summary>
    public CoolingSettings Normalize()
    {
        // The case fans follow the coolant or the graphics card; the processor drives only the motherboard headers.
        CurveSource source = CaseSource == CurveSource.GraphicsCard ? CurveSource.GraphicsCard : CurveSource.Coolant;
        CoolingPreset preset = Enum.IsDefined(Preset) ? Preset : CoolingPreset.Quiet;
        CoolingSettings fixedUp = this with
        {
            CaseSource = source,
            Preset = preset,
            PumpCurve = Current(CoolingTarget.Pump, PumpCurve, CurveSource.Coolant),
            RadiatorCurve = Current(CoolingTarget.RadiatorFans, RadiatorCurve, CurveSource.Coolant),
            CaseCurve = Current(CoolingTarget.CaseFans, CaseCurve, source)
        };
        return fixedUp with
        {
            PumpCurve = fixedUp.SafeCurve(CoolingTarget.Pump),
            RadiatorCurve = fixedUp.SafeCurve(CoolingTarget.RadiatorFans),
            CaseCurve = fixedUp.SafeCurve(CoolingTarget.CaseFans),
            BoardCurve = fixedUp.SafeCurve(CoolingTarget.BoardFans),
            CaseFansWhenClosed = Math.Clamp(CaseFansWhenClosed, CoolingLimits.FanMinimum, CoolingLimits.Maximum)
        };
    }
}

/// <summary>
/// The presets, in °C to percent. Balanced is the profile this PC ran before Soltex drove its cooler. Quiet holds the
/// minimum duties (pump 30%, fans 25%) up to 36 °C coolant, which light use stays under, then rises quickly, so a game
/// brings the pump to 50% by 39 °C. Performance starts higher. Every preset reaches 100% at the source's full-speed point.
/// </summary>
public static class CoolingPresets
{
    public static FanCurve For(CoolingPreset preset, CoolingTarget target, CurveSource source)
    {
        (int, int)[] points = (preset, target, source) switch
        {
            (CoolingPreset.Balanced, CoolingTarget.Pump, _) => [(20, 50), (25, 50), (35, 60), (40, 75), (45, 90), (50, 100)],
            (CoolingPreset.Performance, CoolingTarget.Pump, _) => [(20, 70), (30, 75), (35, 85), (40, 100), (50, 100)],
            (_, CoolingTarget.Pump, _) => [(20, 30), (36, 30), (39, 50), (43, 70), (47, 90), (50, 100)],

            (CoolingPreset.Balanced, CoolingTarget.RadiatorFans, _) => [(20, 25), (25, 25), (30, 30), (35, 45), (40, 65), (45, 85), (50, 100)],
            (CoolingPreset.Performance, CoolingTarget.RadiatorFans, _) => [(20, 40), (30, 50), (35, 70), (40, 90), (45, 100), (50, 100)],
            (_, CoolingTarget.RadiatorFans, _) => [(20, 25), (36, 25), (39, 40), (43, 60), (47, 85), (50, 100)],

            (CoolingPreset.Balanced, CoolingTarget.CaseFans, CurveSource.GraphicsCard) => [(20, 25), (50, 25), (60, 40), (68, 60), (76, 85), (85, 100)],
            (CoolingPreset.Performance, CoolingTarget.CaseFans, CurveSource.GraphicsCard) => [(20, 40), (45, 45), (55, 60), (65, 80), (75, 100), (85, 100)],
            (_, CoolingTarget.CaseFans, CurveSource.GraphicsCard) => [(20, 25), (55, 25), (65, 35), (72, 55), (78, 75), (85, 100)],

            (CoolingPreset.Balanced, CoolingTarget.BoardFans, _) => [(20, 25), (45, 25), (60, 40), (70, 60), (80, 85), (90, 100)],
            (CoolingPreset.Performance, CoolingTarget.BoardFans, _) => [(20, 40), (40, 45), (55, 60), (65, 80), (75, 100), (90, 100)],
            (_, CoolingTarget.BoardFans, _) => [(20, 25), (50, 25), (65, 35), (75, 55), (82, 75), (90, 100)],

            (CoolingPreset.Balanced, CoolingTarget.CaseFans, _) => [(20, 25), (28, 25), (33, 40), (38, 60), (43, 85), (50, 100)],
            (CoolingPreset.Performance, CoolingTarget.CaseFans, _) => [(20, 40), (30, 55), (35, 75), (40, 95), (45, 100), (50, 100)],
            _ => [(20, 25), (36, 25), (40, 40), (44, 65), (48, 90), (50, 100)]
        };
        return new FanCurve([.. points.Select(p => new CurvePoint(p.Item1, p.Item2))]);
    }
}
