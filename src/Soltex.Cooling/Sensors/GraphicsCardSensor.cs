using System.Runtime.InteropServices;
using System.Text;

namespace Soltex.Cooling.Sensors;

/// <summary>One graphics card reading. Fan values are null when the card doesn't report them.</summary>
public sealed record GraphicsCardReading(string Name, double Temperature, int? FanPercent, int? FanRpm);

/// <summary>Reads the graphics card's temperature and fans. Read-only: the card's own driver keeps controlling its fans.</summary>
public interface IGraphicsCardSensor : IDisposable
{
    /// <summary>The first card's reading, or null when there is no supported card or it didn't answer.</summary>
    GraphicsCardReading? Read();
}

/// <summary>
/// NVIDIA cards, through the management library the NVIDIA driver installs (nvml.dll in System32). Nothing is downloaded
/// or installed; without an NVIDIA driver every read returns null.
/// </summary>
public sealed unsafe class NvidiaGraphicsCardSensor : IGraphicsCardSensor
{
    private const int Success = 0, TemperatureGpu = 0, NameLength = 96;
    private readonly object gate = new();
    private IntPtr library;
    private bool initialized, unavailable;
    private IntPtr device;
    private string name = "Graphics card";
    private delegate* unmanaged<int> init;
    private delegate* unmanaged<int> shutdown;
    private delegate* unmanaged<uint, IntPtr*, int> handleByIndex;
    private delegate* unmanaged<IntPtr, byte*, uint, int> getName;
    private delegate* unmanaged<IntPtr, int, uint*, int> getTemperature;
    private delegate* unmanaged<IntPtr, uint*, int> getFanSpeed;
    private delegate* unmanaged<IntPtr, FanSpeedInfo*, int> getFanSpeedRpm;

    [StructLayout(LayoutKind.Sequential)]
    private struct FanSpeedInfo
    {
        public uint Version;
        public uint Fan;
        public uint Speed;
    }

    public GraphicsCardReading? Read()
    {
        lock (gate)
        {
            if (!EnsureStarted()) return null;
            uint temperature;
            if (getTemperature(device, TemperatureGpu, &temperature) != Success) return null;
            int? percent = null, rpm = null;
            uint speed;
            if (getFanSpeed is not null && getFanSpeed(device, &speed) == Success) percent = (int)Math.Min(speed, 100u);
            if (getFanSpeedRpm is not null)
            {
                FanSpeedInfo info = new() { Version = (uint)sizeof(FanSpeedInfo) | (1u << 24), Fan = 0 };
                if (getFanSpeedRpm(device, &info) == Success) rpm = (int)Math.Min(info.Speed, 20000u);
            }
            return new GraphicsCardReading(name, temperature, percent, rpm);
        }
    }

    private bool EnsureStarted()
    {
        if (initialized) return true;
        if (unavailable) return false;
        unavailable = true;
        string path = Path.Combine(Environment.SystemDirectory, "nvml.dll");
        if (!File.Exists(path) || !NativeLibrary.TryLoad(path, out library)) return false;
        init = (delegate* unmanaged<int>)Export("nvmlInit_v2");
        shutdown = (delegate* unmanaged<int>)Export("nvmlShutdown");
        handleByIndex = (delegate* unmanaged<uint, IntPtr*, int>)Export("nvmlDeviceGetHandleByIndex_v2");
        getName = (delegate* unmanaged<IntPtr, byte*, uint, int>)Export("nvmlDeviceGetName");
        getTemperature = (delegate* unmanaged<IntPtr, int, uint*, int>)Export("nvmlDeviceGetTemperature");
        getFanSpeed = (delegate* unmanaged<IntPtr, uint*, int>)Export("nvmlDeviceGetFanSpeed");
        getFanSpeedRpm = (delegate* unmanaged<IntPtr, FanSpeedInfo*, int>)Export("nvmlDeviceGetFanSpeedRPM");
        if (init is null || shutdown is null || handleByIndex is null || getTemperature is null || init() != Success)
        {
            NativeLibrary.Free(library);
            library = IntPtr.Zero;
            return false;
        }
        IntPtr first;
        if (handleByIndex(0, &first) != Success)
        {
            shutdown();
            NativeLibrary.Free(library);
            library = IntPtr.Zero;
            return false;
        }
        device = first;
        if (getName is not null)
        {
            byte* buffer = stackalloc byte[NameLength];
            if (getName(device, buffer, NameLength) == Success)
            {
                string text = Encoding.UTF8.GetString(buffer, new ReadOnlySpan<byte>(buffer, NameLength).IndexOf((byte)0) is var end and >= 0 ? end : NameLength).Trim();
                if (text.Length > 0) name = text;
            }
        }
        initialized = true;
        unavailable = false;
        return true;
    }

    private IntPtr Export(string symbol) => NativeLibrary.TryGetExport(library, symbol, out IntPtr address) ? address : IntPtr.Zero;

    public void Dispose()
    {
        lock (gate)
        {
            if (initialized) shutdown();
            if (library != IntPtr.Zero) NativeLibrary.Free(library);
            library = IntPtr.Zero;
            initialized = false;
            unavailable = true;
        }
    }
}
