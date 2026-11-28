namespace Soltex.Cooling.Devices;

public enum FanKind { None, Dc, Pwm }

/// <summary>One speed report from the fan controller, per channel.</summary>
public sealed record FanControllerStatus(IReadOnlyList<FanKind> Kinds, IReadOnlyList<int> Rpm, IReadOnlyList<int> Duty, int NoiseDb);

/// <summary>
/// The NZXT RGB &amp; Fan Controller and Smart Device V2 message format, written from the published protocol notes and
/// checked against a 1E71:201F controller: 64-byte reports whose first byte is the message type. The controller only
/// takes fixed duties (no stored curves); it keeps the last one while it has power.
/// <list type="bullet">
/// <item><c>60 02 01 E8 03 01 E8 03</c>: report every second. <c>60 03</c>: look for fans again (resets duties).</item>
/// <item><c>67 02</c>: speeds. Fan type per channel at byte 16+i (1 DC, 2 PWM), rpm at 24+2i (low byte first), duty at
/// 40+i. <c>67 04</c> carries voltages, <c>61 03</c> answers a fan search with the types at the same place.</item>
/// <item><c>62 01 mm d0 d1 d2</c>: set duties; bit i of mm selects channel i. A duty of 0 stops a fan, so every channel
/// is always sent, inside the limits.</item>
/// </list>
/// </summary>
public static class FanControllerProtocol
{
    public const ushort VendorId = 0x1E71;
    public const int Channels = 3;
    private static readonly ushort[] ProductIds = [0x2006, 0x200D, 0x200F, 0x2009, 0x200E, 0x2010, 0x2011, 0x2019, 0x2020, 0x201F];

    public static bool Supports(ushort vendorId, ushort productId) => vendorId == VendorId && ProductIds.Contains(productId);

    public static byte[] ReportEverySecond() => [0x60, 0x02, 0x01, 0xE8, 0x03, 0x01, 0xE8, 0x03];
    public static byte[] FindFans() => [0x60, 0x03];

    public static bool TryParseStatus(ReadOnlySpan<byte> report, out FanControllerStatus? status)
    {
        status = null;
        if (report.Length < 57 || report[0] != 0x67 || report[1] != 0x02) return false;
        FanKind[] kinds = new FanKind[Channels];
        int[] rpm = new int[Channels], duty = new int[Channels];
        for (int i = 0; i < Channels; i++)
        {
            kinds[i] = Kind(report[16 + i]);
            rpm[i] = report[24 + 2 * i] | report[25 + 2 * i] << 8;
            duty[i] = Math.Min((int)report[40 + i], 100);
        }
        status = new FanControllerStatus(kinds, rpm, duty, report[56]);
        return true;
    }

    /// <summary>The fan types in a fan search answer (<c>61 03</c>).</summary>
    public static bool TryParseFanSearch(ReadOnlySpan<byte> report, out FanKind[] kinds)
    {
        kinds = [];
        if (report.Length < 16 + Channels || report[0] != 0x61 || report[1] != 0x03) return false;
        kinds = new FanKind[Channels];
        for (int i = 0; i < Channels; i++) kinds[i] = Kind(report[16 + i]);
        return true;
    }

    /// <summary>The report that sets every channel. Refuses duties below <see cref="CoolingLimits.FanMinimum"/> or above 100.</summary>
    public static byte[] SetDuties(IReadOnlyList<int> duties)
    {
        ArgumentNullException.ThrowIfNull(duties);
        if (duties.Count != Channels) throw new ArgumentException("The controller has three fan channels.", nameof(duties));
        byte[] report = new byte[3 + 8];
        report[0] = 0x62;
        report[1] = 0x01;
        report[2] = (1 << Channels) - 1;
        for (int i = 0; i < Channels; i++)
        {
            int duty = duties[i];
            if (duty < CoolingLimits.FanMinimum || duty > CoolingLimits.Maximum)
                throw new ArgumentOutOfRangeException(nameof(duties), $"Duty {duty}% is outside {CoolingLimits.FanMinimum}–100%.");
            report[3 + i] = (byte)duty;
        }
        return report;
    }

    private static FanKind Kind(byte value) => value switch { 1 => FanKind.Dc, 2 => FanKind.Pwm, _ => FanKind.None };
}
