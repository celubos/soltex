using LibreHardwareMonitor.Hardware;

namespace Soltex.Cooling.Board;

/// <summary>
/// The motherboard's fan headers (its super I/O chip) and the processor temperature, through LibreHardwareMonitorLib and the
/// separately installed PawnIO driver. Needs administrator rights, so only the cooling helper uses it. Only the motherboard
/// and the processor are opened: no drives, memory or graphics cards.
/// </summary>
public sealed class LhmBoardHardware : IBoardHardware
{
    private readonly Computer computer = new() { IsMotherboardEnabled = true, IsCpuEnabled = true };
    private readonly Dictionary<string, IControl> controls = new(StringComparer.Ordinal);
    private readonly HashSet<string> touched = new(StringComparer.Ordinal);
    private bool disposed;

    public LhmBoardHardware() => computer.Open();

    public BoardSample Read()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        string board = "Motherboard";
        string? chip = null;
        double? cpu = null;
        List<BoardHeader> headers = [];
        controls.Clear();
        foreach (IHardware hardware in computer.Hardware)
        {
            hardware.Update();
            foreach (IHardware sub in hardware.SubHardware) sub.Update();
            if (hardware.HardwareType == HardwareType.Cpu) cpu ??= CpuTemperature(hardware);
            if (hardware.HardwareType != HardwareType.Motherboard) continue;
            board = hardware.Name;
            foreach (IHardware sub in hardware.SubHardware)
            {
                if (sub.HardwareType == HardwareType.SuperIO) chip ??= sub.Name;
                if (sub.HardwareType is not (HardwareType.SuperIO or HardwareType.EmbeddedController)) continue;
                ISensor[] fans = [.. sub.Sensors.Where(s => s.SensorType == SensorType.Fan)];
                ISensor[] duties = [.. sub.Sensors.Where(s => s.SensorType == SensorType.Control)];
                foreach (ISensor fan in fans)
                {
                    ISensor? duty = duties.FirstOrDefault(d => d.Index == fan.Index);
                    string id = (duty?.Identifier ?? fan.Identifier).ToString();
                    bool controllable = sub.HardwareType == HardwareType.SuperIO && duty?.Control is not null;
                    if (controllable) controls[id] = duty!.Control;
                    headers.Add(new BoardHeader(id, fan.Name, (int)Math.Round(fan.Value ?? 0), duty?.Value is { } v ? (int)Math.Round(v) : null,
                        controllable, IsPump(fan.Name), false));
                }
            }
        }
        return new BoardSample(board, chip, cpu, headers);
    }

    /// <summary>The package temperature (Intel), Tctl/Tdie (AMD), or the hottest core.</summary>
    private static double? CpuTemperature(IHardware cpu)
    {
        ISensor[] temperatures = [.. cpu.Sensors.Where(s => s.SensorType == SensorType.Temperature && s.Value is > 0)];
        ISensor? best = temperatures.FirstOrDefault(s => s.Name.Equals("CPU Package", StringComparison.OrdinalIgnoreCase))
            ?? temperatures.FirstOrDefault(s => s.Name.StartsWith("Core (Tctl", StringComparison.OrdinalIgnoreCase))
            ?? temperatures.FirstOrDefault(s => s.Name.Equals("Core Max", StringComparison.OrdinalIgnoreCase));
        if (best?.Value is { } value) return value;
        return temperatures.Length == 0 ? null : temperatures.Max(s => s.Value!.Value);
    }

    internal static bool IsPump(string name) =>
        name.Contains("pump", StringComparison.OrdinalIgnoreCase) || name.Contains("AIO", StringComparison.Ordinal);

    public void SetDuty(string id, int duty)
    {
        if (!controls.TryGetValue(id, out IControl? control)) return;
        float value = Math.Clamp(duty, Math.Max(control.MinSoftwareValue, CoolingLimits.FanMinimum), Math.Min(control.MaxSoftwareValue, CoolingLimits.Maximum));
        control.SetSoftware(value);
        touched.Add(id);
    }

    public void SetAuto(string id)
    {
        if (!controls.TryGetValue(id, out IControl? control)) return;
        control.SetDefault();
        touched.Remove(id);
    }

    public void Dispose()
    {
        if (disposed) return;
        foreach (string id in touched.ToArray())
        {
            try { SetAuto(id); }
            catch (Exception error) when (error is not OutOfMemoryException) { System.Diagnostics.Trace.WriteLine("A header could not be given back: " + error.Message); }
        }
        computer.Close();
        disposed = true;
    }
}
