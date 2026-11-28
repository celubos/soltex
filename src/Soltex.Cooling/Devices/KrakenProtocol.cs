namespace Soltex.Cooling.Devices;

/// <summary>One status report from the Kraken. <paramref name="Coolant"/> is null when the cooler's sensor reads nonsense.</summary>
public readonly record struct KrakenStatus(double? Coolant, int PumpRpm, int PumpDuty, int FanRpm, int FanDuty);

/// <summary>
/// The NZXT Kraken 2023 (USB 1E71:300E) message format, written from the published protocol notes and checked against
/// the device: 64-byte reports whose first byte is the message type.
/// <list type="bullet">
/// <item><c>70 02 01 B8 01</c>, <c>70 01</c>: start reporting status every half second.</item>
/// <item><c>74 01</c> asks for status; status arrives as <c>75 01</c> (asked) or <c>75 02</c> (reported): coolant °C at
/// byte 15 with tenths at 16, pump rpm at 17–18 and duty at 19, fan rpm at 23–24 and duty at 25 (rpm low byte first).</item>
/// <item><c>72 cc 01 ff</c> + 40 duties stores a curve for 20–59 °C, one percent value per degree (cc 01 pump, 02 fans;
/// ff 01 for the fans). The cooler itself follows it, with or without software running, until it loses power.</item>
/// </list>
/// </summary>
public static class KrakenProtocol
{
    public const ushort VendorId = 0x1E71;
    public const ushort Kraken2023 = 0x300E;
    public const int ReportLength = 64;
    /// <summary>A stored curve has one duty per degree from 20 to 59 °C.</summary>
    public const int CurveLowest = 20, CurvePoints = 40;

    public static bool Supports(ushort vendorId, ushort productId) => vendorId == VendorId && productId == Kraken2023;

    public static byte[] StartReporting() => [0x70, 0x02, 0x01, 0xB8, 0x01];
    public static byte[] FinishStart() => [0x70, 0x01];
    public static byte[] StatusRequest() => [0x74, 0x01];

    public static bool IsStatus(ReadOnlySpan<byte> report) => report.Length >= 26 && report[0] == 0x75 && report[1] is 0x01 or 0x02;

    public static bool TryParseStatus(ReadOnlySpan<byte> report, out KrakenStatus status)
    {
        status = default;
        if (!IsStatus(report)) return false;
        double? coolant = null;
        byte whole = report[15], tenths = report[16];
        if (!(whole == 0xFF && tenths == 0xFF) && tenths <= 9)
        {
            double value = whole + tenths / 10.0;
            if (CurveRange.Coolant.IsSane(value)) coolant = value;
        }
        status = new KrakenStatus(coolant, report[17] | report[18] << 8, Math.Min((int)report[19], 100), report[23] | report[24] << 8, Math.Min((int)report[25], 100));
        return true;
    }

    /// <summary>
    /// The 40 duties to store for a curve: one per degree from 20 to 59 °C, rounded up, never below
    /// <paramref name="minimumDuty"/>, 100% from 50 °C (the curve's full-speed point) and at the last point.
    /// </summary>
    public static byte[] StoredDuties(FanCurve curve, int minimumDuty)
    {
        ArgumentNullException.ThrowIfNull(curve);
        FanCurve safe = curve.Sanitize(minimumDuty, CurveRange.Coolant);
        byte[] duties = new byte[CurvePoints];
        for (int i = 0; i < CurvePoints; i++)
        {
            int temperature = CurveLowest + i;
            int duty = temperature >= CurveRange.Coolant.FullSpeed || i == CurvePoints - 1
                ? CoolingLimits.Maximum
                : (int)Math.Ceiling(safe.DutyAt(temperature) - 1e-9);
            duties[i] = (byte)Math.Clamp(duty, minimumDuty, CoolingLimits.Maximum);
        }
        return duties;
    }

    /// <summary>
    /// The report that stores a curve. Refuses duties outside the safety limits, so no caller can send the pump below
    /// <see cref="CoolingLimits.PumpMinimum"/> or the fans below <see cref="CoolingLimits.FanMinimum"/>.
    /// </summary>
    public static byte[] CurveReport(KrakenChannel channel, ReadOnlySpan<byte> duties)
    {
        if (duties.Length != CurvePoints) throw new ArgumentException("A stored curve has 40 duties.", nameof(duties));
        int minimum = channel == KrakenChannel.Pump ? CoolingLimits.PumpMinimum : CoolingLimits.FanMinimum;
        foreach (byte duty in duties)
            if (duty < minimum || duty > CoolingLimits.Maximum)
                throw new ArgumentOutOfRangeException(nameof(duties), $"Duty {duty}% is outside {minimum}–100%.");
        byte[] report = new byte[4 + CurvePoints];
        report[0] = 0x72;
        report[1] = channel == KrakenChannel.Pump ? (byte)0x01 : (byte)0x02;
        report[2] = 0x01;
        report[3] = channel == KrakenChannel.Pump ? (byte)0x00 : (byte)0x01;
        duties.CopyTo(report.AsSpan(4));
        return report;
    }

    /// <summary>The duty the cooler runs at for a coolant temperature, given the duties it stores (it uses the whole degree).</summary>
    public static int StoredDutyAt(ReadOnlySpan<byte> duties, double coolant)
    {
        if (duties.Length != CurvePoints) throw new ArgumentException("A stored curve has 40 duties.", nameof(duties));
        int index = Math.Clamp((int)Math.Floor(coolant) - CurveLowest, 0, CurvePoints - 1);
        return duties[index];
    }
}

public enum KrakenChannel { Pump, Fans }
