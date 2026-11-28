using System.IO;
using System.Threading.Channels;
using Soltex.Cooling;
using Soltex.Cooling.Devices;
using Soltex.Cooling.Hid;
using Soltex.Cooling.Sensors;

namespace Soltex.Cooling.Tests;

/// <summary>A clock the tests move by hand. Timers still run in real time (waits for device replies use them).</summary>
internal sealed class ManualTime : TimeProvider
{
    private DateTimeOffset now = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => now;
    public void Advance(TimeSpan by) => now += by;
}

/// <summary>A device on the fake bus: answers writes and produces reports, byte for byte like the real one.</summary>
internal abstract class FakeDevice
{
    private readonly Lock gate = new();
    public abstract HidDeviceInfo Info { get; }
    public List<byte[]> Writes { get; } = [];
    public List<string> Violations { get; } = [];
    /// <summary>Reports the device sends without being asked (every read gets one), like a device set up to report.</summary>
    public bool Streams { get; set; } = true;
    /// <summary>Unplugged: every read and write fails.</summary>
    public bool Unplugged { get; set; }
    internal Channel<byte[]> Pending { get; } = System.Threading.Channels.Channel.CreateUnbounded<byte[]>();

    public void Receive(byte[] report)
    {
        lock (gate) Writes.Add(report);
        Handle(report);
    }

    public byte[][] WritesOf(byte type)
    {
        lock (gate) return [.. Writes.Where(w => w.Length > 0 && w[0] == type)];
    }

    /// <summary>Every write that changes the device (anything but a status request).</summary>
    public byte[][] Changes()
    {
        lock (gate) return [.. Writes.Where(w => !(w.Length >= 2 && w[0] == 0x74 && w[1] == 0x01))];
    }

    protected abstract void Handle(byte[] report);
    public abstract byte[] StatusReport(bool asked);
}

internal sealed class FakeKraken : FakeDevice
{
    public override HidDeviceInfo Info { get; } = new(@"\\?\hid#vid_1e71&pid_300e&mi_01#fake", 0x1E71, 0x300E, 0x0200, "NZXT Kraken Base", 64, 64, 0xFF00, 1);
    public double Coolant { get; set; } = 30.8;
    public bool SensorBroken { get; set; }
    public bool PumpStopped { get; set; }
    /// <summary>What the cooler stores, as it ships: pump 70%, fans 50%.</summary>
    public byte[] Pump { get; set; } = Enumerable.Repeat((byte)70, 40).ToArray();
    public byte[] Fans { get; set; } = Enumerable.Repeat((byte)50, 40).ToArray();

    /// <summary>Lost power since anything started it: it answers nothing until it gets the start messages.</summary>
    public bool Cold { get; set; }

    protected override void Handle(byte[] report)
    {
        if (report.Length >= 2 && report[0] == 0x70 && report[1] == 0x01) { Cold = false; Streams = true; }
        if (Cold) return;
        if (report.Length >= 2 && report[0] == 0x74 && report[1] == 0x01) Pending.Writer.TryWrite(StatusReport(asked: true));
        if (report.Length > 0 && report[0] == 0x72)
        {
            if (report.Length < 44 || report[2] != 0x01) { Violations.Add("Malformed curve report."); return; }
            byte[] duties = report[4..44];
            bool pump = report[1] == 0x01 && report[3] == 0x00;
            bool fans = report[1] == 0x02 && report[3] == 0x01;
            int minimum = pump ? CoolingLimits.PumpMinimum : CoolingLimits.FanMinimum;
            if (!pump && !fans) Violations.Add("Unknown curve channel.");
            if (duties.Any(d => d < minimum || d > 100)) Violations.Add(FormattableString.Invariant($"Unsafe duty in a {(pump ? "pump" : "fan")} curve: {string.Join(',', duties)}"));
            if (pump) Pump = duties; else if (fans) Fans = duties;
        }
    }

    public int PumpDuty => KrakenProtocol.StoredDutyAt(Pump, Coolant);
    public int FanDuty => KrakenProtocol.StoredDutyAt(Fans, Coolant);

    public override byte[] StatusReport(bool asked)
    {
        byte[] r = new byte[64];
        r[0] = 0x75;
        r[1] = asked ? (byte)0x01 : (byte)0x02;
        if (SensorBroken) { r[15] = 0xFF; r[16] = 0xFF; }
        else
        {
            r[15] = (byte)Math.Floor(Coolant);
            r[16] = (byte)Math.Round((Coolant - Math.Floor(Coolant)) * 10);
        }
        int pumpRpm = PumpStopped ? 0 : PumpDuty * 39, fanRpm = FanDuty * 25;
        r[17] = (byte)pumpRpm; r[18] = (byte)(pumpRpm >> 8); r[19] = (byte)PumpDuty;
        r[23] = (byte)fanRpm; r[24] = (byte)(fanRpm >> 8); r[25] = (byte)FanDuty;
        return r;
    }
}

internal sealed class FakeFanController : FakeDevice
{
    public override HidDeviceInfo Info { get; } = new(@"\\?\hid#vid_1e71&pid_201f#fake", 0x1E71, 0x201F, 0x0107, "NZXT RGB & Fan Controller", 64, 64, 0xFF00, 1);
    public int[] Duty { get; } = [25, 25, 25];
    public byte[] Kinds { get; private set; } = [2, 2, 0];
    /// <summary>The fan types a fan search finds (a fan plugged in since the controller last looked), or null for no change.</summary>
    public byte[]? AfterSearch { get; set; }

    protected override void Handle(byte[] report)
    {
        if (report.Length >= 2 && report[0] == 0x60 && report[1] == 0x02) Streams = true;
        if (report.Length >= 2 && report[0] == 0x60 && report[1] == 0x03)
        {
            Duty[0] = Duty[1] = Duty[2] = 40;
            if (AfterSearch is { } found) Kinds = found;
        }
        if (report.Length > 0 && report[0] == 0x62)
        {
            if (report.Length < 6 || report[1] != 0x01) { Violations.Add("Malformed duty report."); return; }
            for (int i = 0; i < 3; i++)
            {
                if ((report[2] & (1 << i)) == 0) { if (report[3 + i] == 0) Violations.Add("A channel left out was sent duty 0 (stops the fan)."); continue; }
                if (report[3 + i] < 25 || report[3 + i] > 100) Violations.Add(FormattableString.Invariant($"Unsafe fan duty {report[3 + i]}."));
                Duty[i] = report[3 + i];
            }
        }
    }

    public override byte[] StatusReport(bool asked)
    {
        byte[] r = new byte[64];
        r[0] = 0x67; r[1] = 0x02;
        for (int i = 0; i < 3; i++)
        {
            r[16 + i] = Kinds[i];
            int rpm = Kinds[i] == 0 ? 0 : Duty[i] * 23;
            r[24 + 2 * i] = (byte)rpm; r[25 + 2 * i] = (byte)(rpm >> 8);
            r[40 + i] = (byte)Duty[i]; r[48 + i] = (byte)Duty[i];
        }
        return r;
    }
}

internal sealed class FakeBus(params FakeDevice[] devices) : IHidBus
{
    public List<FakeDevice> Devices { get; } = [.. devices];
    public int Opens { get; private set; }

    public IReadOnlyList<HidDeviceInfo> Find(ushort vendorId) => [.. Devices.Where(d => !d.Unplugged && d.Info.VendorId == vendorId).Select(d => d.Info)];

    public IHidChannel Open(HidDeviceInfo device)
    {
        FakeDevice fake = Devices.Single(d => d.Info == device);
        if (fake.Unplugged) throw new IOException("Not connected.");
        Opens++;
        return new FakeChannel(fake);
    }
}

internal sealed class FakeChannel(FakeDevice device) : IHidChannel
{
    private bool disposed;
    public HidDeviceInfo Device => device.Info;

    public Task WriteAsync(ReadOnlyMemory<byte> report, CancellationToken cancellationToken)
    {
        if (disposed || device.Unplugged) throw new IOException("The device is gone.");
        device.Receive(report.ToArray());
        return Task.CompletedTask;
    }

    public async Task<byte[]?> ReadAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (disposed || device.Unplugged) throw new IOException("The device is gone.");
        if (device.Pending.Reader.TryRead(out byte[]? queued)) return queued;
        using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(device.Streams ? TimeSpan.FromMilliseconds(15) : timeout);
        try { return await device.Pending.Reader.ReadAsync(limit.Token); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            if (device.Unplugged) throw new IOException("The device is gone.");
            return device.Streams ? device.StatusReport(asked: false) : null;
        }
    }

    public void Dispose() => disposed = true;
}

internal sealed class FakeGraphics : IGraphicsCardSensor
{
    public double? Temperature { get; set; } = 40;
    public GraphicsCardReading? Read() => Temperature is { } t ? new GraphicsCardReading("Test card", t, 0, 0) : null;
    public void Dispose() { }
}

internal sealed class FakeConflicts : ICoolingConflicts
{
    public List<CoolingConflict> Items { get; } = [];
    public int Searches { get; private set; }
    public IReadOnlyList<CoolingConflict> Find() { Searches++; return [.. Items]; }
    public string? TurnOff(CoolingConflict conflict)
    {
        Items.RemoveAll(c => c.Id == conflict.Id);
        return null;
    }
}

/// <summary>A motherboard with fan headers, as the helper sees it through LibreHardwareMonitor.</summary>
internal sealed class FakeBoard : Soltex.Cooling.Board.IBoardHardware
{
    public double? Cpu { get; set; } = 45;
    public List<(string Id, string Name, int Rpm, bool Pump, bool Controllable)> Headers { get; } =
    [
        ("cpu", "CPU Fan", 900, false, true),
        ("pump", "AIO Pump", 2000, true, true),
        ("chassis", "Chassis Fan #1", 700, false, true),
        ("empty", "Chassis Fan #2", 0, false, true),
        ("ec", "Water Flow", 300, false, false)
    ];
    public Dictionary<string, int> Duty { get; } = new(StringComparer.Ordinal);
    public HashSet<string> Auto { get; } = new(StringComparer.Ordinal);
    public List<string> Violations { get; } = [];
    public int Writes { get; private set; }

    public Soltex.Cooling.Board.BoardSample Read() => new("Test board", "NCT6798D", Cpu,
        [.. Headers.Select(h => new Soltex.Cooling.Board.BoardHeader(h.Id, h.Name, h.Rpm, Duty.TryGetValue(h.Id, out int d) ? d : 40, h.Controllable, h.Pump, false))]);

    public void SetDuty(string id, int duty)
    {
        (string Id, string Name, int Rpm, bool Pump, bool Controllable) header = Headers.Single(h => h.Id == id);
        if (!header.Controllable) Violations.Add("A read-only header was written.");
        if (duty < (header.Pump ? CoolingLimits.PumpMinimum : CoolingLimits.FanMinimum) || duty > 100) Violations.Add(FormattableString.Invariant($"Unsafe duty {duty}% on {header.Name}."));
        Duty[id] = duty;
        Auto.Remove(id);
        Writes++;
    }

    public void SetAuto(string id)
    {
        Duty.Remove(id);
        Auto.Add(id);
    }

    public void Dispose() { }
}

/// <summary>The helper as Soltex sees it, without a pipe: a controller over a fake board that steps on every read.</summary>
internal sealed class FakeBoardLink(Soltex.Cooling.Board.BoardController controller) : Soltex.Cooling.Board.IBoardLink
{
    public Soltex.Cooling.Board.HelperState State { get; set; } = Soltex.Cooling.Board.HelperState.Running;
    public int Configures { get; private set; }

    public Task<Soltex.Cooling.Board.BoardReading?> ReadAsync(CancellationToken cancellationToken)
    {
        if (State != Soltex.Cooling.Board.HelperState.Running) return Task.FromResult<Soltex.Cooling.Board.BoardReading?>(null);
        controller.Step();
        return Task.FromResult<Soltex.Cooling.Board.BoardReading?>(controller.Reading);
    }

    public Task<bool> ConfigureAsync(Soltex.Cooling.Board.BoardConfig config, CancellationToken cancellationToken)
    {
        if (State != Soltex.Cooling.Board.HelperState.Running) return Task.FromResult(false);
        controller.Configure(config);
        Configures++;
        return Task.FromResult(true);
    }
}
