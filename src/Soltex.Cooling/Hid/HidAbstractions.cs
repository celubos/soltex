namespace Soltex.Cooling.Hid;

/// <summary>
/// One HID interface as Windows lists it. Report lengths are Windows' own: they include the leading report-id byte,
/// which is 0 for devices that do not number their reports.
/// </summary>
public sealed record HidDeviceInfo(
    string Path,
    ushort VendorId,
    ushort ProductId,
    ushort Release,
    string? Product,
    int InputReportLength,
    int OutputReportLength,
    ushort UsagePage,
    ushort Usage);

/// <summary>An open HID interface. A report's first byte is its report id, as these coolers use it: the message type.</summary>
public interface IHidChannel : IDisposable
{
    HidDeviceInfo Device { get; }

    /// <summary>Sends one output report, zero-padded to the device's report length.</summary>
    Task WriteAsync(ReadOnlyMemory<byte> report, CancellationToken cancellationToken);

    /// <summary>The next input report, or null when none arrived within <paramref name="timeout"/>.</summary>
    Task<byte[]?> ReadAsync(TimeSpan timeout, CancellationToken cancellationToken);
}

/// <summary>Finds and opens HID interfaces. The Windows implementation needs no driver and no administrator rights.</summary>
public interface IHidBus
{
    IReadOnlyList<HidDeviceInfo> Find(ushort vendorId);

    /// <summary>Opens the interface for reading and writing; throws <see cref="IOException"/> when it can't be opened.</summary>
    IHidChannel Open(HidDeviceInfo device);
}
