using System.Diagnostics;
using System.Text.Json;
using Soltex.Cooling;
using Soltex.Cooling.Board;
using Soltex.Cooling.Devices;
using Soltex.Cooling.Tests;

List<(string Name, Func<Task> Test)> tests =
[
    ("A curve interpolates between points and is flat beyond its ends", CurveInterpolatesAsync),
    ("Sanitizing a curve enforces minimums, order, rising duty and full speed", SanitizeEnforcesLimitsAsync),
    ("Every preset is already safe and reaches 100% at its full-speed point", PresetsAreSafeAsync),
    ("Balanced matches the curves this PC ran before Soltex", BalancedMatchesInterimCurvesAsync),
    ("Stored Kraken duties cover 20-59 °C, round up and end at 100%", StoredDutiesAreSafeAsync),
    ("Kraken curve reports have the documented header and refuse unsafe duties", CurveReportsRefuseUnsafeDutiesAsync),
    ("A Kraken status captured on real hardware parses", KrakenStatusParsesAsync),
    ("A broken or nonsense coolant reading counts as no reading", KrakenNonsenseIsRejectedAsync),
    ("A fan controller status captured on real hardware parses", FanControllerStatusParsesAsync),
    ("Fan controller duty reports set every channel and refuse unsafe duties", FanDutiesRefuseUnsafeAsync),
    ("The duty follower rises at once and falls only past the hysteresis", FollowerHasHysteresisAsync),
    ("The duty follower runs at 100% without a sane temperature", FollowerFailsSafeAsync),
    ("Settings normalize unsafe values and survive a JSON round trip", SettingsNormalizeAsync),
    ("Curves left at 1.4.0's Quiet move to today's Quiet; edited curves stay", QuietCurvesFromOlderVersionsMoveAsync),
    ("Quiet holds the minimums through light use and is at 50% pump by 39 °C", QuietHoldsThroughLightUseAsync),
    ("With control off, nothing is written to either device", ControlOffOnlyReadsAsync),
    ("Kraken control stores the chosen curves in the cooler", KrakenStoresCurvesAsync),
    ("While another program sets the coolers, Soltex only reads them", ConflictBlocksWritesAsync),
    ("Turning the other program off lets Soltex take over", TurningConflictOffTakesOverAsync),
    ("A failed coolant sensor sends the Kraken and case fans to 100%", SensorFailureRunsFullAsync),
    ("A stopped pump sends every fan to 100%", PumpStopRunsFullAsync),
    ("Case fans follow coolant with hysteresis and hit 100% at 50 °C", CaseFansFollowCoolantAsync),
    ("Case fans keep a briefly missing source and run full when it stays away", CaseFanSourceGraceAsync),
    ("Stopping or turning control off leaves the case fans at their closed speed", CaseFansLeftSafeAsync),
    ("Curves changed by something else are restored, then Soltex gives up", DriftIsRestoredThenGivenUpAsync),
    ("An unplugged Kraken is found again and gets its curves back", UnpluggedKrakenRecoversAsync),
    ("A silent fan controller is set up only when Soltex may write", SilentControllerSetupAsync),
    ("A Kraken that lost power is started before its sensor is judged", ColdKrakenIsStartedFirstAsync),
    ("A fan plugged into a free controller port is found when Soltex starts driving", NewCaseFanIsFoundAsync),
    ("The board controller drives only headers with fans, never below the limits", BoardDrivesWithinLimitsAsync),
    ("The board controller runs at 100% without a sane processor temperature", BoardFailsSafeAsync),
    ("The board controller gives headers back to the BIOS when turned off or stopped", BoardReleasesHeadersAsync),
    ("The board controller drives headers that report no speed only when asked", BoardDrivesSilentHeadersWhenAskedAsync),
    ("The helper pipe answers reads and configures and rejects anything else", BoardPipeRoundTripAsync),
    ("Soltex hands the helper its config and sends it again after the helper restarts", ServiceConfiguresHelperAsync),
    ("Scheduled tasks that run liquidctl are found, directly or through a script", TaskConflictsAreFoundAsync),
    ("Script paths are read from task command lines", ScriptsAreReadFromCommandLinesAsync)
];

int failed = 0;
Stopwatch suite = Stopwatch.StartNew();
foreach ((string name, Func<Task> test) in tests)
{
    Stopwatch stopwatch = Stopwatch.StartNew();
    try
    {
        await test();
        Console.WriteLine($"PASS  {name} ({stopwatch.Elapsed.TotalMilliseconds:F1} ms)");
    }
    catch (Exception exception)
    {
        failed++;
        Console.WriteLine($"FAIL  {name} ({stopwatch.Elapsed.TotalMilliseconds:F1} ms)");
        Console.WriteLine("      " + exception.Message);
    }
}
suite.Stop();
Console.WriteLine();
Console.WriteLine($"{tests.Count - failed}/{tests.Count} tests passed.");
Console.WriteLine($"MEASURE cooling_suite tests={tests.Count} failed={failed} total_ms={suite.Elapsed.TotalMilliseconds:F1}");
return failed == 0 ? 0 : 1;

static FanCurve Curve(params (int T, int D)[] points) => new([.. points.Select(p => new CurvePoint(p.T, p.D))]);

static Task CurveInterpolatesAsync()
{
    FanCurve curve = Curve((30, 30), (40, 50));
    Near(30, curve.DutyAt(10), 0.001);
    Near(40, curve.DutyAt(35), 0.001);
    Near(50, curve.DutyAt(70), 0.001);
    Near(100, new FanCurve([]).DutyAt(30), 0.001);
    Near(100, curve.DutyAt(double.NaN), 0.001);
    FanCurve flat = FanCurve.Flat(35, CurveRange.Coolant);
    Near(35, flat.DutyAt(33), 0.001);
    Near(35, flat.DutyAt(49), 0.001);
    Near(100, flat.DutyAt(50), 0.001);
    Equal(flat, flat.Sanitize(25, CurveRange.Coolant));
    return Task.CompletedTask;
}

static Task SanitizeEnforcesLimitsAsync()
{
    FanCurve safe = Curve((45, 30), (25, 10), (35, 20), (55, 40), (35, 60)).Sanitize(50, CurveRange.Coolant);
    // 25 -> 50 (minimum), 35 -> 60 (last wins), 45 -> 60 (never lower), 50 -> 100 (full speed), 55 dropped.
    Equal("25 °C 50%, 35 °C 60%, 45 °C 60%, 50 °C 100%", safe.ToString());
    Equal("20 °C 100%, 50 °C 100%", new FanCurve([]).Sanitize(25, CurveRange.Coolant).ToString());
    FanCurve many = new([.. Enumerable.Range(0, 20).Select(i => new CurvePoint(20 + i, 30 + i))]);
    FanCurve trimmed = many.Sanitize(25, CurveRange.Coolant);
    True(trimmed.Points.Count <= FanCurve.MaximumPoints, "A sanitized curve has too many points.");
    Equal(100, trimmed.Points[^1].Duty);
    Equal(50, trimmed.Points[^1].Temperature);
    FanCurve gpu = Curve((20, 25), (90, 40)).Sanitize(25, CurveRange.GraphicsCard);
    Equal("20 °C 25%, 85 °C 100%", gpu.ToString());
    return Task.CompletedTask;
}

static Task PresetsAreSafeAsync()
{
    foreach (CoolingPreset preset in new[] { CoolingPreset.Quiet, CoolingPreset.Balanced, CoolingPreset.Performance })
    foreach (CoolingTarget target in Enum.GetValues<CoolingTarget>())
    foreach (CurveSource source in target == CoolingTarget.CaseFans ? new[] { CurveSource.Coolant, CurveSource.GraphicsCard } : new[] { CoolingSettings.Default.SourceFor(target) })
    {
        FanCurve curve = CoolingPresets.For(preset, target, source);
        CurveRange range = CurveRange.For(source);
        int minimum = CoolingSettings.MinimumFor(target);
        Equal(curve, curve.Sanitize(minimum, range));
        True(curve.Points.All(p => p.Duty >= minimum), $"{preset} {target} goes below {minimum}%.");
        Equal(100, (int)curve.DutyAt(range.FullSpeed));
    }
    // Quiet never runs faster than Balanced, and Balanced never faster than Performance.
    foreach (CoolingTarget target in Enum.GetValues<CoolingTarget>())
    for (int t = 20; t <= 100; t++)
    {
        CurveSource source = CoolingSettings.Default.SourceFor(target);
        double quiet = CoolingPresets.For(CoolingPreset.Quiet, target, source).DutyAt(t);
        double balanced = CoolingPresets.For(CoolingPreset.Balanced, target, source).DutyAt(t);
        double performance = CoolingPresets.For(CoolingPreset.Performance, target, source).DutyAt(t);
        True(quiet <= balanced + 0.001 && balanced <= performance + 0.001, $"Presets are out of order for {target} at {t} °C.");
    }
    return Task.CompletedTask;
}

static Task BalancedMatchesInterimCurvesAsync()
{
    // The liquidctl curves set by hand before Soltex (coolant °C -> %).
    FanCurve pump = Curve((25, 50), (35, 60), (40, 75), (45, 90), (50, 100));
    FanCurve fans = Curve((25, 25), (30, 30), (35, 45), (40, 65), (45, 85), (50, 100));
    for (int t = 25; t <= 50; t++)
    {
        Near(pump.DutyAt(t), CoolingPresets.For(CoolingPreset.Balanced, CoolingTarget.Pump, CurveSource.Coolant).DutyAt(t), 0.001);
        Near(fans.DutyAt(t), CoolingPresets.For(CoolingPreset.Balanced, CoolingTarget.RadiatorFans, CurveSource.Coolant).DutyAt(t), 0.001);
    }
    return Task.CompletedTask;
}

static Task StoredDutiesAreSafeAsync()
{
    byte[] pump = KrakenProtocol.StoredDuties(Curve((20, 10), (40, 70)), CoolingLimits.PumpMinimum);
    Equal(40, pump.Length);
    True(pump.All(d => d >= CoolingLimits.PumpMinimum && d <= 100), "Stored pump duties leave the pump's range.");
    Equal(CoolingLimits.PumpMinimum, (int)pump[0]);
    Equal(70, (int)pump[40 - 20]);
    True(pump[30..].All(d => d == 100), "Stored duties are not 100% from 50 °C.");
    Equal(100, (int)pump[^1]);
    byte[] fans = KrakenProtocol.StoredDuties(Curve((30, 30), (35, 45)), CoolingLimits.FanMinimum);
    Equal(33, (int)fans[31 - 20]); // 31 °C -> 33% exactly
    Equal(34, (int)KrakenProtocol.StoredDuties(Curve((30, 30), (37, 52)), CoolingLimits.FanMinimum)[31 - 20]); // 33.14 rounds up
    Equal(33, KrakenProtocol.StoredDutyAt(fans, 31.9));
    Equal(30, KrakenProtocol.StoredDutyAt(fans, 30.8));
    Equal(100, KrakenProtocol.StoredDutyAt(fans, 75));
    return Task.CompletedTask;
}

static Task CurveReportsRefuseUnsafeDutiesAsync()
{
    byte[] pump = KrakenProtocol.CurveReport(KrakenChannel.Pump, Enumerable.Repeat((byte)50, 40).ToArray());
    SequenceEqual<byte>([0x72, 0x01, 0x01, 0x00], pump[..4]);
    Equal(44, pump.Length);
    byte[] fans = KrakenProtocol.CurveReport(KrakenChannel.Fans, Enumerable.Repeat((byte)25, 40).ToArray());
    SequenceEqual<byte>([0x72, 0x02, 0x01, 0x01], fans[..4]);
    Throws<ArgumentOutOfRangeException>(() => KrakenProtocol.CurveReport(KrakenChannel.Pump, Enumerable.Repeat((byte)(CoolingLimits.PumpMinimum - 1), 40).ToArray()));
    Throws<ArgumentOutOfRangeException>(() => KrakenProtocol.CurveReport(KrakenChannel.Fans, Enumerable.Repeat((byte)24, 40).ToArray()));
    Throws<ArgumentOutOfRangeException>(() => KrakenProtocol.CurveReport(KrakenChannel.Fans, Enumerable.Repeat((byte)101, 40).ToArray()));
    Throws<ArgumentException>(() => KrakenProtocol.CurveReport(KrakenChannel.Fans, new byte[39]));
    return Task.CompletedTask;
}

static Task KrakenStatusParsesAsync()
{
    // Captured from this PC's Kraken 2023 (firmware 2.0.0); serial bytes zeroed.
    byte[] report = Convert.FromHexString("7502" + new string('0', 24) + "011E086708373701FFEC021E1E" + new string('0', 74));
    True(KrakenProtocol.TryParseStatus(report, out KrakenStatus status), "The status did not parse.");
    Near(30.8, status.Coolant ?? 0, 0.001);
    Equal(2151, status.PumpRpm);
    Equal(55, status.PumpDuty);
    Equal(748, status.FanRpm);
    Equal(30, status.FanDuty);
    report[1] = 0x01;
    True(KrakenProtocol.TryParseStatus(report, out _), "An asked-for status did not parse.");
    report[0] = 0x11;
    True(!KrakenProtocol.TryParseStatus(report, out _), "A firmware reply parsed as status.");
    return Task.CompletedTask;
}

static Task KrakenNonsenseIsRejectedAsync()
{
    byte[] report = new byte[64];
    report[0] = 0x75; report[1] = 0x02;
    report[15] = 0xFF; report[16] = 0xFF;
    True(KrakenProtocol.TryParseStatus(report, out KrakenStatus broken) && broken.Coolant is null, "A broken sensor gave a temperature.");
    report[15] = 90; report[16] = 0;
    True(KrakenProtocol.TryParseStatus(report, out KrakenStatus hot) && hot.Coolant is null, "90 °C coolant was trusted.");
    report[15] = 2; report[16] = 0;
    True(KrakenProtocol.TryParseStatus(report, out KrakenStatus cold) && cold.Coolant is null, "2 °C coolant was trusted.");
    report[15] = 30; report[16] = 12;
    True(KrakenProtocol.TryParseStatus(report, out KrakenStatus tenths) && tenths.Coolant is null, "A tenths byte above 9 was trusted.");
    True(!KrakenProtocol.TryParseStatus(report.AsSpan(0, 20), out _), "A short report parsed.");
    return Task.CompletedTask;
}

static Task FanControllerStatusParsesAsync()
{
    // Captured from this PC's RGB & Fan Controller (1E71:201F, firmware 1.7.0); serial bytes zeroed.
    byte[] report = Convert.FromHexString("6702" + new string('0', 24) + "03FF02020000000000003E024302000000000000000000000000191919000000000019191900000000000000000000000000");
    True(FanControllerProtocol.TryParseStatus(report, out FanControllerStatus? status) && status is not null, "The status did not parse.");
    SequenceEqual<FanKind>([FanKind.Pwm, FanKind.Pwm, FanKind.None], status!.Kinds.ToArray());
    SequenceEqual<int>([574, 579, 0], status.Rpm.ToArray());
    SequenceEqual<int>([25, 25, 25], status.Duty.ToArray());
    report[1] = 0x04;
    True(!FanControllerProtocol.TryParseStatus(report, out _), "A voltage report parsed as speeds.");
    return Task.CompletedTask;
}

static Task FanDutiesRefuseUnsafeAsync()
{
    SequenceEqual<byte>([0x62, 0x01, 0x07, 30, 40, 100, 0, 0, 0, 0, 0], FanControllerProtocol.SetDuties([30, 40, 100]));
    Throws<ArgumentOutOfRangeException>(() => FanControllerProtocol.SetDuties([0, 40, 40]));
    Throws<ArgumentOutOfRangeException>(() => FanControllerProtocol.SetDuties([24, 40, 40]));
    Throws<ArgumentOutOfRangeException>(() => FanControllerProtocol.SetDuties([40, 101, 40]));
    Throws<ArgumentException>(() => FanControllerProtocol.SetDuties([40, 40]));
    True(FanControllerProtocol.Supports(0x1E71, 0x201F) && !FanControllerProtocol.Supports(0x1E71, 0x300E), "Product ids are mixed up.");
    True(KrakenProtocol.Supports(0x1E71, 0x300E) && !KrakenProtocol.Supports(0x1E71, 0x3008), "An untested Kraken would be driven.");
    return Task.CompletedTask;
}

static Task FollowerHasHysteresisAsync()
{
    FanCurve curve = Curve((30, 30), (40, 50));
    DutyFollower follower = new();
    CurveRange range = CurveRange.Coolant; // 2 °C hysteresis
    Equal(40, follower.Next(35, curve, range, 25));
    Equal(46, follower.Next(38, curve, range, 25)); // rises at once
    Equal(46, follower.Next(37, curve, range, 25)); // 37 + 2 = 39 asks 48 > 46: stays
    Equal(46, follower.Next(36, curve, range, 25)); // 36 + 2 = 38 asks 46: stays
    Equal(44, follower.Next(34, curve, range, 25)); // 34 + 2 asks 42: drops 2 at a time
    Equal(42, follower.Next(34, curve, range, 25));
    Equal(42, follower.Next(34, curve, range, 25));
    Equal(25, new DutyFollower().Next(10, Curve((30, 10), (40, 50)), range, 25)); // never below the minimum
    return Task.CompletedTask;
}

static Task FollowerFailsSafeAsync()
{
    DutyFollower follower = new();
    FanCurve curve = Curve((30, 30), (40, 50));
    Equal(100, follower.Next(null, curve, CurveRange.Coolant, 25));
    Equal(100, follower.Next(95, curve, CurveRange.Coolant, 25));
    Equal(100, follower.Next(double.NaN, curve, CurveRange.Coolant, 25));
    Equal(100, follower.Next(0.5, curve, CurveRange.GraphicsCard, 25));
    return Task.CompletedTask;
}

static Task SettingsNormalizeAsync()
{
    CoolingSettings odd = new()
    {
        Preset = (CoolingPreset)42,
        CaseSource = (CurveSource)7,
        PumpCurve = Curve((20, 5), (60, 5)),
        CaseFansWhenClosed = 3
    };
    CoolingSettings normal = odd.Normalize();
    Equal(CoolingPreset.Quiet, normal.Preset);
    Equal(CurveSource.Coolant, normal.CaseSource);
    True(normal.PumpCurve.Points.All(p => p.Duty >= CoolingLimits.PumpMinimum), "A normalized pump curve goes below the pump minimum.");
    Equal(100, normal.PumpCurve.Points[^1].Duty);
    Equal(25, normal.CaseFansWhenClosed);
    CoolingSettings edited = CoolingSettings.Default.WithCurve(CoolingTarget.RadiatorFans, Curve((20, 30), (40, 70)));
    Equal(CoolingPreset.Custom, edited.Preset);
    CoolingSettings back = JsonSerializer.Deserialize<CoolingSettings>(JsonSerializer.Serialize(edited))!;
    Equal(edited, back);
    CoolingSettings gpu = CoolingSettings.Default.WithPreset(CoolingPreset.Balanced).WithCaseSource(CurveSource.GraphicsCard);
    Equal(CoolingPresets.For(CoolingPreset.Balanced, CoolingTarget.CaseFans, CurveSource.GraphicsCard), gpu.CaseCurve);
    return Task.CompletedTask;
}

static Task QuietCurvesFromOlderVersionsMoveAsync()
{
    CoolingSettings old = CoolingSettings.Default with
    {
        PumpCurve = Curve((20, 50), (33, 50), (37, 60), (41, 75), (45, 90), (50, 100)),
        RadiatorCurve = Curve((20, 25), (31, 25), (35, 35), (39, 55), (43, 75), (47, 90), (50, 100)),
        CaseCurve = Curve((20, 25), (32, 25), (36, 35), (40, 55), (45, 80), (50, 100)),
        BoardCurve = Curve((20, 25), (50, 25), (65, 35), (75, 55), (83, 71), (90, 100)),
        Preset = CoolingPreset.Custom
    };
    CoolingSettings moved = JsonSerializer.Deserialize<CoolingSettings>(JsonSerializer.Serialize(old))!.Normalize();
    Equal(CoolingPresets.For(CoolingPreset.Quiet, CoolingTarget.Pump, CurveSource.Coolant), moved.PumpCurve);
    Equal(CoolingPresets.For(CoolingPreset.Quiet, CoolingTarget.RadiatorFans, CurveSource.Coolant), moved.RadiatorCurve);
    Equal(CoolingPresets.For(CoolingPreset.Quiet, CoolingTarget.CaseFans, CurveSource.Coolant), moved.CaseCurve);
    Equal(old.BoardCurve, moved.BoardCurve); // edited: kept
    CoolingSettings edited = old with { PumpCurve = Curve((20, 55), (40, 70), (50, 100)) };
    Equal(edited.PumpCurve, edited.Normalize().PumpCurve);
    Equal(moved, moved.Normalize()); // moving happens once
    return Task.CompletedTask;
}

static Task QuietHoldsThroughLightUseAsync()
{
    FanCurve pump = CoolingPresets.For(CoolingPreset.Quiet, CoolingTarget.Pump, CurveSource.Coolant);
    FanCurve radiator = CoolingPresets.For(CoolingPreset.Quiet, CoolingTarget.RadiatorFans, CurveSource.Coolant);
    FanCurve caseFans = CoolingPresets.For(CoolingPreset.Quiet, CoolingTarget.CaseFans, CurveSource.Coolant);
    byte[] stored = KrakenProtocol.StoredDuties(pump, CoolingLimits.PumpMinimum);
    for (double coolant = 28; coolant <= 36; coolant += 0.5)
    {
        Equal(CoolingLimits.PumpMinimum, KrakenProtocol.StoredDutyAt(stored, coolant));
        Near(25, radiator.DutyAt(coolant), 0.001);
        Near(25, caseFans.DutyAt(coolant), 0.001);
    }
    True(KrakenProtocol.StoredDutyAt(stored, 39) >= 50, "A game does not bring the pump to 50% by 39 °C.");
    Equal(100, KrakenProtocol.StoredDutyAt(stored, 50));
    return Task.CompletedTask;
}

static async Task ControlOffOnlyReadsAsync()
{
    await using Rig rig = await Rig.CreateAsync(CoolingSettings.Default, watching: true);
    await rig.StepsAsync(4);
    Equal(0, rig.Kraken.Changes().Length);
    Equal(0, rig.Fans.Changes().Length);
    Equal(ControlState.Off, rig.Service.Snapshot.Kraken?.State);
    Equal(ControlState.Off, rig.Service.Snapshot.FanController?.State);
    Near(30.8, rig.Service.Snapshot.Kraken?.Coolant ?? 0, 0.01);
    Equal(70, rig.Service.Snapshot.Kraken?.PumpDuty);
    rig.AssertSafe();
}

static async Task KrakenStoresCurvesAsync()
{
    CoolingSettings settings = CoolingSettings.Default with { ControlKraken = true };
    await using Rig rig = await Rig.CreateAsync(settings);
    await rig.StepsAsync(2);
    SequenceEqual(KrakenProtocol.StoredDuties(settings.PumpCurve, CoolingLimits.PumpMinimum), rig.Kraken.Pump);
    SequenceEqual(KrakenProtocol.StoredDuties(settings.RadiatorCurve, 25), rig.Kraken.Fans);
    Equal(1, rig.Kraken.WritesOf(0x70).Count(w => w[1] == 0x02));
    Equal(ControlState.Following, rig.Service.Snapshot.Kraken?.State);
    Equal(CoolingLimits.PumpMinimum, rig.Service.Snapshot.Kraken?.PumpDuty); // Quiet at 30.8 °C: the pump at its minimum
    int stores = rig.Kraken.WritesOf(0x72).Length;
    await rig.StepsAsync(3);
    Equal(stores, rig.Kraken.WritesOf(0x72).Length); // stored once, not every step
    Equal(0, rig.Fans.Changes().Length);
    rig.AssertSafe();
}

static async Task ConflictBlocksWritesAsync()
{
    CoolingSettings settings = CoolingSettings.Default with { ControlKraken = true, ControlCaseFans = true };
    await using Rig rig = await Rig.CreateAsync(settings, conflict: true);
    rig.Fans.Streams = false; // even a silent controller isn't set up while blocked
    await rig.StepsAsync(3);
    Equal(0, rig.Kraken.Changes().Length);
    Equal(0, rig.Fans.Changes().Length);
    Equal(ControlState.Waiting, rig.Service.Snapshot.Kraken?.State);
    Equal(1, rig.Service.Snapshot.Conflicts.Count);
    rig.AssertSafe();
}

static async Task TurningConflictOffTakesOverAsync()
{
    CoolingSettings settings = CoolingSettings.Default with { ControlKraken = true, ControlCaseFans = true };
    await using Rig rig = await Rig.CreateAsync(settings, conflict: true);
    await rig.StepsAsync(2);
    Equal(0, rig.Kraken.Changes().Length);
    Equal(null, await rig.Service.TurnOffAsync(rig.Service.Snapshot.Conflicts[0]));
    await rig.StepsAsync(2);
    Equal(0, rig.Service.Snapshot.Conflicts.Count);
    SequenceEqual(KrakenProtocol.StoredDuties(settings.PumpCurve, CoolingLimits.PumpMinimum), rig.Kraken.Pump);
    Equal(ControlState.Following, rig.Service.Snapshot.FanController?.State);
    rig.AssertSafe();
}

static async Task SensorFailureRunsFullAsync()
{
    CoolingSettings settings = CoolingSettings.Default with { ControlKraken = true, ControlCaseFans = true };
    await using Rig rig = await Rig.CreateAsync(settings);
    await rig.StepsAsync(2);
    rig.Kraken.SensorBroken = true;
    await rig.StepsAsync(2);
    True(rig.Kraken.Pump.All(d => d == 100) && rig.Kraken.Fans.All(d => d == 100), "The Kraken was not sent to 100%.");
    Equal(ControlState.FullSpeed, rig.Service.Snapshot.Kraken?.State);
    True(rig.Service.Snapshot.Problems.Any(p => p.Severity == ProblemSeverity.Critical), "No critical problem was shown.");
    // Case fans follow coolant, which is gone too.
    await rig.StepsAsync(6);
    True(rig.Fans.Duty.All(d => d == 100), "Case fans were not sent to 100%.");
    rig.Kraken.SensorBroken = false;
    await rig.StepsAsync(2);
    SequenceEqual(KrakenProtocol.StoredDuties(settings.PumpCurve, CoolingLimits.PumpMinimum), rig.Kraken.Pump);
    rig.AssertSafe();
}

static async Task PumpStopRunsFullAsync()
{
    CoolingSettings settings = CoolingSettings.Default with { ControlKraken = true, ControlCaseFans = true };
    await using Rig rig = await Rig.CreateAsync(settings);
    await rig.StepsAsync(2);
    rig.Kraken.PumpStopped = true;
    await rig.StepsAsync(5); // 2 s per step: past the 5 s limit
    True(rig.Kraken.Fans.All(d => d == 100), "Radiator fans were not sent to 100%.");
    True(rig.Fans.Duty.All(d => d == 100), "Case fans were not sent to 100%.");
    True(rig.Service.Snapshot.Problems.Any(p => p.Message.Contains("pump isn't turning", StringComparison.Ordinal)), "The stopped pump was not reported.");
    rig.AssertSafe();
}

static async Task CaseFansFollowCoolantAsync()
{
    CoolingSettings settings = CoolingSettings.Default with { ControlCaseFans = true, CaseCurve = Curve((30, 30), (40, 50)), Preset = CoolingPreset.Custom };
    await using Rig rig = await Rig.CreateAsync(settings);
    rig.Kraken.Coolant = 35;
    await rig.StepsAsync(2);
    SequenceEqual<int>([40, 40, 40], rig.Fans.Duty);
    rig.Kraken.Coolant = 34;
    await rig.StepsAsync(2);
    SequenceEqual<int>([40, 40, 40], rig.Fans.Duty); // inside the hysteresis
    rig.Kraken.Coolant = 50;
    await rig.StepsAsync(1);
    SequenceEqual<int>([100, 100, 100], rig.Fans.Duty);
    Equal(0, rig.Kraken.Changes().Length); // Kraken control is off
    rig.AssertSafe();
}

static async Task CaseFanSourceGraceAsync()
{
    CoolingSettings settings = (CoolingSettings.Default with { ControlCaseFans = true }).WithCaseSource(CurveSource.GraphicsCard);
    await using Rig rig = await Rig.CreateAsync(settings);
    rig.Graphics.Temperature = 40;
    await rig.StepsAsync(2);
    SequenceEqual<int>([25, 25, 25], rig.Fans.Duty);
    rig.Graphics.Temperature = null;
    await rig.StepsAsync(2); // 4 s without a reading: keeps the last one
    SequenceEqual<int>([25, 25, 25], rig.Fans.Duty);
    await rig.StepsAsync(4); // 12 s: counts as failed
    SequenceEqual<int>([100, 100, 100], rig.Fans.Duty);
    Equal(ControlState.FullSpeed, rig.Service.Snapshot.FanController?.State);
    rig.AssertSafe();
}

static async Task CaseFansLeftSafeAsync()
{
    CoolingSettings settings = CoolingSettings.Default with { ControlCaseFans = true };
    await using (Rig rig = await Rig.CreateAsync(settings))
    {
        await rig.StepsAsync(2);
        SequenceEqual<int>([25, 25, 25], rig.Fans.Duty);
        rig.Service.Apply(settings with { ControlCaseFans = false });
        await rig.StepsAsync(1);
        SequenceEqual<int>([40, 40, 40], rig.Fans.Duty);
        int writes = rig.Fans.Changes().Length;
        await rig.StepsAsync(2);
        Equal(writes, rig.Fans.Changes().Length);
        rig.AssertSafe();
    }
    Rig second = await Rig.CreateAsync(settings with { CaseFansWhenClosed = 55 });
    await second.StepsAsync(2);
    await second.Service.StopAsync();
    SequenceEqual<int>([55, 55, 55], second.Fans.Duty);
    second.AssertSafe();
    await second.DisposeAsync();
}

static async Task DriftIsRestoredThenGivenUpAsync()
{
    CoolingSettings settings = CoolingSettings.Default with { ControlKraken = true };
    await using Rig rig = await Rig.CreateAsync(settings);
    await rig.StepsAsync(3);
    byte[] expected = KrakenProtocol.StoredDuties(settings.PumpCurve, CoolingLimits.PumpMinimum);
    for (int round = 0; round < 3; round++)
    {
        rig.Kraken.Pump = Enumerable.Repeat((byte)80, 40).ToArray();
        await rig.StepsAsync(4);
        SequenceEqual(expected, rig.Kraken.Pump);
    }
    rig.Kraken.Pump = Enumerable.Repeat((byte)80, 40).ToArray();
    await rig.StepsAsync(5);
    Equal(80, (int)rig.Kraken.Pump[0]);
    Equal(ControlState.Failed, rig.Service.Snapshot.Kraken?.State);
    True(rig.Service.Snapshot.Problems.Any(p => p.Message.Contains("keeps changing", StringComparison.Ordinal)), "Giving up was not reported.");
    rig.AssertSafe();
}

static async Task UnpluggedKrakenRecoversAsync()
{
    CoolingSettings settings = CoolingSettings.Default with { ControlKraken = true };
    await using Rig rig = await Rig.CreateAsync(settings);
    await rig.StepsAsync(2);
    rig.Kraken.Unplugged = true;
    await rig.StepsAsync(2);
    Equal(null, rig.Service.Snapshot.Kraken);
    // Plugged back in after losing power: its stored curves are back to the factory ones.
    rig.Kraken.Pump = Enumerable.Repeat((byte)70, 40).ToArray();
    rig.Kraken.Unplugged = false;
    await rig.StepsAsync(6);
    SequenceEqual(KrakenProtocol.StoredDuties(settings.PumpCurve, CoolingLimits.PumpMinimum), rig.Kraken.Pump);
    Equal(2, rig.Kraken.WritesOf(0x70).Count(w => w[1] == 0x02));
    rig.AssertSafe();
}

static async Task SilentControllerSetupAsync()
{
    await using (Rig reading = await Rig.CreateAsync(CoolingSettings.Default, watching: true, fansStream: false))
    {
        await reading.StepsAsync(1);
        Equal(0, reading.Fans.Changes().Length);
    }
    await using Rig rig = await Rig.CreateAsync(CoolingSettings.Default with { ControlCaseFans = true }, fansStream: false);
    await rig.StepsAsync(2);
    // Once to make it report, once more with the fan search Soltex runs when it starts driving the fans.
    Equal(2, rig.Fans.WritesOf(0x60).Count(w => w[1] == 0x02));
    Equal(1, rig.Fans.WritesOf(0x60).Count(w => w[1] == 0x03));
    True(rig.Fans.Duty.All(d => d == 25), "The case fans were not set after set-up.");
    rig.AssertSafe();
}

static async Task ColdKrakenIsStartedFirstAsync()
{
    await using (Rig reading = await Rig.CreateAsync(CoolingSettings.Default, watching: true, coldKraken: true))
    {
        await reading.StepsAsync(2);
        Equal(0, reading.Kraken.Changes().Length); // control off: it is only asked, never started
    }
    CoolingSettings settings = CoolingSettings.Default with { ControlKraken = true };
    await using Rig rig = await Rig.CreateAsync(settings, coldKraken: true);
    await rig.StepsAsync(2);
    SequenceEqual(KrakenProtocol.StoredDuties(settings.PumpCurve, CoolingLimits.PumpMinimum), rig.Kraken.Pump);
    True(!rig.Kraken.Pump.All(d => d == 100), "A cold Kraken was sent to full speed instead of being started.");
    Equal(ControlState.Following, rig.Service.Snapshot.Kraken?.State);
    rig.AssertSafe();
}

static Task BoardDrivesWithinLimitsAsync()
{
    FakeBoard board = new() { Cpu = 60 };
    using BoardController controller = new(board, "1.4.0", new ManualTime());
    controller.Configure(new BoardConfig(true, Curve((20, 25), (60, 40), (90, 100)), []));
    controller.Step();
    Equal(40, board.Duty["cpu"]);
    Equal(40, board.Duty["pump"]);
    Equal(40, board.Duty["chassis"]);
    True(!board.Duty.ContainsKey("empty") && !board.Duty.ContainsKey("ec"), "An empty or read-only header was driven.");
    True(controller.Reading.Following && controller.Reading.Sample.Headers.Single(h => h.Id == "cpu").Managed, "The reading does not say the headers are driven.");
    int writes = board.Writes;
    controller.Step();
    Equal(writes, board.Writes); // nothing changed, nothing written
    controller.Configure(new BoardConfig(true, Curve((20, 5), (89, 5)), [])); // 5% everywhere becomes 25%
    controller.Step();
    Equal(38, board.Duty["cpu"]); // slows down 2% a step
    for (int i = 0; i < 10; i++) controller.Step();
    Equal(25, board.Duty["cpu"]);
    Equal(CoolingLimits.PumpMinimum, board.Duty["pump"]); // a header named as a pump never goes below the pump minimum
    True(board.Violations.Count == 0, string.Join(" ", board.Violations));
    return Task.CompletedTask;
}

static Task BoardFailsSafeAsync()
{
    FakeBoard board = new() { Cpu = 50 };
    ManualTime time = new();
    using BoardController controller = new(board, "1.4.0", time);
    controller.Configure(new BoardConfig(true, Curve((20, 25), (90, 100)), []));
    controller.Step();
    True(board.Duty["cpu"] < 100, "50 °C ran at full speed.");
    board.Cpu = null;
    time.Advance(TimeSpan.FromSeconds(4));
    controller.Step();
    True(board.Duty["cpu"] < 100, "A reading missed once already ran at full speed.");
    time.Advance(TimeSpan.FromSeconds(8));
    controller.Step();
    True(board.Duty.Values.All(d => d == 100), "A missing processor temperature did not run the fans at full speed.");
    True(controller.Reading.FullSpeed && controller.Reading.Problems.Count > 0, "Full speed was not reported.");
    board.Cpu = 50;
    controller.Step();
    board.Cpu = 250; // nonsense
    time.Advance(TimeSpan.FromSeconds(11));
    controller.Step();
    True(board.Duty.Values.All(d => d == 100), "A nonsense temperature was trusted.");
    True(board.Violations.Count == 0, string.Join(" ", board.Violations));
    return Task.CompletedTask;
}

static Task BoardReleasesHeadersAsync()
{
    FakeBoard board = new();
    BoardController controller = new(board, "1.4.0", new ManualTime());
    FanCurve curve = Curve((20, 30), (90, 100));
    controller.Configure(new BoardConfig(true, curve, []));
    controller.Step();
    Equal(3, board.Duty.Count);
    controller.Configure(new BoardConfig(true, curve, ["chassis"]));
    controller.Step();
    True(board.Duty.Keys.SequenceEqual(["chassis"]) && board.Auto.Contains("cpu") && board.Auto.Contains("pump"), "Headers left out were not given back.");
    controller.Configure(BoardConfig.Off);
    controller.Step();
    True(board.Duty.Count == 0 && board.Auto.Contains("chassis"), "Turning control off did not give the headers back.");
    controller.Configure(new BoardConfig(true, curve, []));
    controller.Step();
    controller.Dispose();
    True(board.Duty.Count == 0, "Stopping the helper left headers driven.");
    controller.Step(); // after stopping, nothing is driven again
    True(board.Duty.Count == 0, "A stopped controller drove a header.");
    return Task.CompletedTask;
}

static async Task BoardPipeRoundTripAsync()
{
    string name = "Soltex.CoolingHelper.Test." + Guid.NewGuid().ToString("N");
    FakeBoard board = new();
    using BoardController controller = new(board, "1.4.0", new ManualTime());
    controller.Step();
    List<BoardConfig> saved = [];
    await using BoardPipeServer server = new(controller, saved.Add, name, BoardPipe.CurrentUserSecurity());
    server.Start();
    BoardPipeClient client = new(name, () => true);
    BoardReading? reading = await client.ReadAsync(CancellationToken.None);
    Equal("Test board", reading?.Sample.Board);
    Equal("1.4.0", reading?.HelperVersion);
    Equal(HelperState.Running, client.State);
    True(await client.ConfigureAsync(new BoardConfig(true, Curve((20, 5), (90, 5)), ["cpu"]), CancellationToken.None), "Configure was refused.");
    True(saved.Count == 1 && saved[0].Curve.Points.All(p => p.Duty >= 25) && saved[0].Headers.SequenceEqual(["cpu"]), "The saved config was not made safe.");
    True(controller.Config.Enabled, "The controller did not get the config.");
    True(!server.Handle("""{"Op":"delete"}""").Ok && !server.Handle("not json").Ok && !server.Handle(null).Ok, "A bad request was accepted.");
    using (MemoryStream huge = new(new byte[BoardPipe.MaximumMessage + 10]))
    {
        try { await BoardPipe.ReadLineAsync(huge, CancellationToken.None); throw new InvalidOperationException("An oversized message was read."); }
        catch (InvalidDataException) { }
    }
    BoardPipeClient missing = new(name + ".none", () => false);
    Equal(null, await missing.ReadAsync(CancellationToken.None));
    Equal(HelperState.NotInstalled, missing.State);
    BoardPipeClient stopped = new(name + ".none", () => true);
    await stopped.ReadAsync(CancellationToken.None);
    Equal(HelperState.NotAnswering, stopped.State);
}

static async Task ServiceConfiguresHelperAsync()
{
    FakeBoard board = new() { Cpu = 55 };
    ManualTime time = new();
    BoardController controller = new(board, "1.4.0", time);
    FakeBoardLink link = new(controller);
    CoolingSettings settings = CoolingSettings.Default with { ControlBoardFans = true };
    await using Rig rig = await Rig.CreateAsync(settings, board: link, time: time);
    await rig.StepsAsync(1);
    Equal(1, link.Configures);
    True(rig.Service.Snapshot.Board?.Reading?.Following == true && board.Duty.ContainsKey("cpu"), "The helper was not set to follow the curve.");
    await rig.StepsAsync(2);
    Equal(1, link.Configures); // unchanged config is not sent again
    link.State = HelperState.NotAnswering;
    await rig.StepsAsync(1);
    Equal(HelperState.NotAnswering, rig.Service.Snapshot.Board?.State);
    True(rig.Service.Snapshot.Problems.Any(p => p.Message.Contains("isn't answering", StringComparison.Ordinal)), "A silent helper was not reported.");
    link.State = HelperState.Running;
    await rig.StepsAsync(1);
    Equal(2, link.Configures); // sent again after the helper came back
    rig.Service.Apply(settings with { ControlBoardFans = false });
    await rig.StepsAsync(1);
    Equal(3, link.Configures);
    True(board.Duty.Count == 0 && board.Auto.Contains("cpu"), "Turning the switch off did not give the headers back.");
    True(board.Violations.Count == 0, string.Join(" ", board.Violations));
}

static async Task NewCaseFanIsFoundAsync()
{
    await using (Rig reading = await Rig.CreateAsync(CoolingSettings.Default, watching: true))
    {
        reading.Fans.AfterSearch = [2, 2, 2];
        await reading.StepsAsync(2);
        Equal(0, reading.Fans.WritesOf(0x60).Length); // only reading: no search
        Equal(FanKind.None, reading.Service.Snapshot.FanController?.Fans[2].Kind);
    }
    await using Rig rig = await Rig.CreateAsync(CoolingSettings.Default with { ControlCaseFans = true });
    rig.Fans.AfterSearch = [2, 2, 2];
    await rig.StepsAsync(3);
    Equal(1, rig.Fans.WritesOf(0x60).Count(w => w[1] == 0x03)); // once per connection
    Equal(FanKind.Pwm, rig.Service.Snapshot.FanController?.Fans[2].Kind);
    SequenceEqual<int>([25, 25, 25], rig.Fans.Duty); // set right after the search reset them
    rig.AssertSafe();
}

static Task BoardDrivesSilentHeadersWhenAskedAsync()
{
    FakeBoard board = new();
    using BoardController controller = new(board, "1.4.2", new ManualTime());
    FanCurve curve = Curve((20, 30), (90, 100));
    controller.Configure(new BoardConfig(true, curve, []));
    controller.Step();
    True(!board.Duty.ContainsKey("empty"), "A header with no speed was driven without being asked.");
    controller.Configure(new BoardConfig(true, curve, [], IncludeSilent: true));
    controller.Step();
    True(board.Duty.ContainsKey("empty") && !board.Duty.ContainsKey("ec"), "Asked to, the helper did not drive a header that reports no speed (or drove a read-only one).");
    True(controller.Reading.Problems.Count == 0, "A hub that reports no speed was called a stopped fan.");
    True(board.Violations.Count == 0, string.Join(" ", board.Violations));
    return Task.CompletedTask;
}

static Task TaskConflictsAreFoundAsync()
{
    const string listing = """
        <!-- \PCSetup - Quiet fan curves -->
        <?xml version="1.0" encoding="UTF-16"?>
        <Task version="1.3" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
          <Settings><DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries></Settings>
          <Actions Context="Author"><Exec><Command>powershell.exe</Command>
          <Arguments>-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File "C:\Users\me\fan-curves\apply-fan-curves.ps1"</Arguments></Exec></Actions>
        </Task>

        <!-- \Direct -->
        <?xml version="1.0" encoding="UTF-16"?>
        <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
          <Actions><Exec><Command>C:\Tools\liquidctl.exe</Command><Arguments>--match kraken set pump speed 60</Arguments></Exec></Actions>
        </Task>

        <!-- \Turned off -->
        <?xml version="1.0" encoding="UTF-16"?>
        <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
          <Settings><Enabled>false</Enabled></Settings>
          <Actions><Exec><Command>liquidctl</Command></Exec></Actions>
        </Task>

        <!-- \Microsoft\Other -->
        <?xml version="1.0" encoding="UTF-16"?>
        <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
          <Actions><Exec><Command>C:\Windows\System32\cleanmgr.exe</Command><Arguments>"C:\Scripts\clean.ps1"</Arguments></Exec></Actions>
        </Task>
        """;
    IReadOnlyList<CoolingConflict> found = WindowsCoolingConflicts.ParseTasks(listing, path =>
        path.EndsWith("apply-fan-curves.ps1", StringComparison.Ordinal) ? "& $py -m liquidctl --match kraken initialize" :
        path.EndsWith("clean.ps1", StringComparison.Ordinal) ? "Remove-Item temp" : null);
    SequenceEqual<string>([@"\PCSetup - Quiet fan curves", @"\Direct"], found.Select(c => c.Id).ToArray());
    True(found.All(c => c.CanTurnOff && c.Kind == ConflictKind.ScheduledTask), "A task conflict can't be turned off.");
    Equal("PCSetup - Quiet fan curves", found[0].Name);
    return Task.CompletedTask;
}

static Task ScriptsAreReadFromCommandLinesAsync()
{
    SequenceEqual<string>([@"C:\Users\me\a b\run.ps1"], WindowsCoolingConflicts.ScriptsIn(@"-File ""C:\Users\me\a b\run.ps1"" -X").ToArray());
    SequenceEqual<string>([@"C:\s\x.cmd", @"D:\y.py"], WindowsCoolingConflicts.ScriptsIn(@"/c C:\s\x.cmd D:\y.py relative.ps1").ToArray());
    Equal(0, WindowsCoolingConflicts.ScriptsIn("-NoProfile").Count());
    return Task.CompletedTask;
}

static void Near(double expected, double actual, double tolerance)
{
    if (Math.Abs(expected - actual) > tolerance) throw new InvalidOperationException($"Expected {expected}, got {actual}.");
}

static void Equal<T>(T expected, T actual)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new InvalidOperationException($"Expected {expected}, got {actual}.");
}

static void SequenceEqual<T>(IEnumerable<T> expected, IEnumerable<T> actual)
{
    if (!expected.SequenceEqual(actual)) throw new InvalidOperationException($"Expected [{string.Join(", ", expected)}], got [{string.Join(", ", actual)}].");
}

static void True(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

static void Throws<TException>(Action action) where TException : Exception
{
    try { action(); }
    catch (TException) { return; }
    throw new InvalidOperationException($"Expected {typeof(TException).Name}.");
}

/// <summary>A service over a fake Kraken, fan controller, graphics card and conflict list, stepped by hand.</summary>
internal sealed class Rig : IAsyncDisposable
{
    public required CoolingService Service { get; init; }
    public required FakeKraken Kraken { get; init; }
    public required FakeFanController Fans { get; init; }
    public required FakeGraphics Graphics { get; init; }
    public required FakeConflicts Conflicts { get; init; }
    public required ManualTime Time { get; init; }

    public static Task<Rig> CreateAsync(CoolingSettings settings, bool watching = false, bool conflict = false, bool fansStream = true, bool coldKraken = false,
        IBoardLink? board = null, ManualTime? time = null)
    {
        FakeKraken kraken = new() { Cold = coldKraken, Streams = !coldKraken };
        FakeFanController fans = new() { Streams = fansStream };
        FakeGraphics graphics = new();
        FakeConflicts conflicts = new();
        if (conflict) conflicts.Items.Add(new CoolingConflict(ConflictKind.ScheduledTask, @"\PCSetup - Quiet fan curves", "PCSetup - Quiet fan curves", "runs liquidctl"));
        time ??= new ManualTime();
        CoolingService service = new(new FakeBus(kraken, fans), graphics, conflicts, time, board);
        service.Apply(settings);
        service.SetWatching(watching);
        return Task.FromResult(new Rig { Service = service, Kraken = kraken, Fans = fans, Graphics = graphics, Conflicts = conflicts, Time = time });
    }

    /// <summary>Steps the service, two seconds apart, as its loop does when the page is closed.</summary>
    public async Task StepsAsync(int count)
    {
        for (int i = 0; i < count; i++)
        {
            Time.Advance(TimeSpan.FromSeconds(2));
            await Task.Delay(40); // let the fake devices report what changed
            await Service.StepAsync(CancellationToken.None);
        }
    }

    /// <summary>No unsafe or malformed report reached either device.</summary>
    public void AssertSafe()
    {
        string[] problems = [.. Kraken.Violations, .. Fans.Violations];
        if (problems.Length > 0) throw new InvalidOperationException(string.Join(" ", problems));
    }

    public ValueTask DisposeAsync() => Service.DisposeAsync();
}
