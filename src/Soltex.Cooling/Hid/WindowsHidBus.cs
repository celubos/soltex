using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace Soltex.Cooling.Hid;

/// <summary>
/// HID through Windows' own HID class driver (hid.dll and SetupAPI): the same access any game controller gets, so it needs
/// no driver, no package and no administrator rights.
/// </summary>
public sealed partial class WindowsHidBus : IHidBus
{
    public IReadOnlyList<HidDeviceInfo> Find(ushort vendorId)
    {
        List<HidDeviceInfo> found = [];
        NativeMethods.HidD_GetHidGuid(out Guid hidClass);
        IntPtr list = NativeMethods.SetupDiGetClassDevsW(ref hidClass, IntPtr.Zero, IntPtr.Zero, DigcfPresent | DigcfDeviceInterface);
        if (list == InvalidHandle) return found;
        try
        {
            for (uint index = 0; ; index++)
            {
                DeviceInterfaceData data = new() { Size = Marshal.SizeOf<DeviceInterfaceData>() };
                if (!NativeMethods.SetupDiEnumDeviceInterfaces(list, IntPtr.Zero, ref hidClass, index, ref data)) break;
                if (InterfacePath(list, ref data) is not { } path) continue;
                if (Describe(path) is { } info && info.VendorId == vendorId) found.Add(info);
            }
        }
        finally { NativeMethods.SetupDiDestroyDeviceInfoList(list); }
        return found;
    }

    public IHidChannel Open(HidDeviceInfo device)
    {
        ArgumentNullException.ThrowIfNull(device);
        SafeFileHandle handle = NativeMethods.CreateFileW(device.Path, GenericRead | GenericWrite, FileShareRead | FileShareWrite,
            IntPtr.Zero, OpenExisting, FileFlagOverlapped, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw new IOException($"The device could not be opened ({new Win32Exception(error).Message}).", error);
        }
        return new WindowsHidChannel(device, handle);
    }

    private static unsafe string? InterfacePath(IntPtr list, ref DeviceInterfaceData data)
    {
        NativeMethods.SetupDiGetDeviceInterfaceDetailW(list, ref data, IntPtr.Zero, 0, out int required, IntPtr.Zero);
        if (required <= 0 || required > 4096) return null;
        IntPtr buffer = Marshal.AllocHGlobal(required);
        try
        {
            // SP_DEVICE_INTERFACE_DETAIL_DATA_W: a DWORD size, then the path. Its declared size is 8 on 64-bit Windows.
            Marshal.WriteInt32(buffer, IntPtr.Size == 8 ? 8 : 6);
            if (!NativeMethods.SetupDiGetDeviceInterfaceDetailW(list, ref data, buffer, required, out _, IntPtr.Zero)) return null;
            return Marshal.PtrToStringUni(buffer + 4);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    /// <summary>Reads a HID interface's ids and report sizes without opening it for reading or writing.</summary>
    private static unsafe HidDeviceInfo? Describe(string path)
    {
        using SafeFileHandle handle = NativeMethods.CreateFileW(path, 0, FileShareRead | FileShareWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (handle.IsInvalid) return null;
        HiddAttributes attributes = new() { Size = Marshal.SizeOf<HiddAttributes>() };
        if (!NativeMethods.HidD_GetAttributes(handle, ref attributes)) return null;
        int input = 0, output = 0;
        ushort usagePage = 0, usage = 0;
        if (NativeMethods.HidD_GetPreparsedData(handle, out IntPtr preparsed))
        {
            try
            {
                HidpCaps caps = default;
                if (NativeMethods.HidP_GetCaps(preparsed, ref caps) == HidpStatusSuccess)
                {
                    input = caps.InputReportByteLength;
                    output = caps.OutputReportByteLength;
                    usagePage = caps.UsagePage;
                    usage = caps.Usage;
                }
            }
            finally { NativeMethods.HidD_FreePreparsedData(preparsed); }
        }
        string? product = null;
        char* text = stackalloc char[128];
        if (NativeMethods.HidD_GetProductString(handle, text, 256)) product = new string(text).Trim();
        return new HidDeviceInfo(path, attributes.VendorId, attributes.ProductId, attributes.Version, product, input, output, usagePage, usage);
    }

    private const uint DigcfPresent = 0x2, DigcfDeviceInterface = 0x10;
    private const uint GenericRead = 0x80000000, GenericWrite = 0x40000000, FileShareRead = 1, FileShareWrite = 2, OpenExisting = 3, FileFlagOverlapped = 0x40000000;
    private const int HidpStatusSuccess = 0x00110000;
    private static readonly IntPtr InvalidHandle = new(-1);

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceInterfaceData
    {
        public int Size;
        public Guid InterfaceClass;
        public int Flags;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HiddAttributes
    {
        public int Size;
        public ushort VendorId;
        public ushort ProductId;
        public ushort Version;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct HidpCaps
    {
        public ushort Usage;
        public ushort UsagePage;
        public ushort InputReportByteLength;
        public ushort OutputReportByteLength;
        public ushort FeatureReportByteLength;
        public fixed ushort Reserved[17];
        public fixed ushort Counts[10];
    }

    private static unsafe partial class NativeMethods
    {
        [LibraryImport("hid.dll")]
        internal static partial void HidD_GetHidGuid(out Guid hidGuid);

        [LibraryImport("hid.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool HidD_GetAttributes(SafeFileHandle device, ref HiddAttributes attributes);

        [LibraryImport("hid.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool HidD_GetPreparsedData(SafeFileHandle device, out IntPtr preparsed);

        [LibraryImport("hid.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool HidD_FreePreparsedData(IntPtr preparsed);

        [LibraryImport("hid.dll")]
        internal static partial int HidP_GetCaps(IntPtr preparsed, ref HidpCaps caps);

        [LibraryImport("hid.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool HidD_GetProductString(SafeFileHandle device, char* buffer, int bufferBytes);

        [LibraryImport("setupapi.dll", SetLastError = true)]
        internal static partial IntPtr SetupDiGetClassDevsW(ref Guid classGuid, IntPtr enumerator, IntPtr parent, uint flags);

        [LibraryImport("setupapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool SetupDiEnumDeviceInterfaces(IntPtr list, IntPtr deviceInfo, ref Guid classGuid, uint index, ref DeviceInterfaceData data);

        [LibraryImport("setupapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool SetupDiGetDeviceInterfaceDetailW(IntPtr list, ref DeviceInterfaceData data, IntPtr detail, int detailSize, out int requiredSize, IntPtr deviceInfo);

        [LibraryImport("setupapi.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool SetupDiDestroyDeviceInfoList(IntPtr list);

        [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
        internal static partial SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    }
}

/// <summary>
/// An open HID interface. Windows hands every open handle its own copy of each input report, so another program
/// reading the same device does not take reports away from this one.
/// </summary>
internal sealed class WindowsHidChannel : IHidChannel
{
    private readonly FileStream stream;
    private readonly SemaphoreSlim writing = new(1, 1);
    private readonly SemaphoreSlim reading = new(1, 1);

    internal WindowsHidChannel(HidDeviceInfo device, SafeFileHandle handle)
    {
        Device = device;
        stream = new FileStream(handle, FileAccess.ReadWrite, bufferSize: 0, isAsync: true);
    }

    public HidDeviceInfo Device { get; }

    public async Task WriteAsync(ReadOnlyMemory<byte> report, CancellationToken cancellationToken)
    {
        // These devices number their reports: a message's first byte is its report id, so it goes out as it is.
        byte[] buffer = new byte[Math.Max(Device.OutputReportLength, report.Length)];
        report.CopyTo(buffer);
        await writing.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { await stream.WriteAsync(buffer, cancellationToken).ConfigureAwait(false); }
        finally { writing.Release(); }
    }

    public async Task<byte[]?> ReadAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[Math.Max(Device.InputReportLength, 2)];
        await reading.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(timeout);
            int count;
            try { count = await stream.ReadAsync(buffer, limit.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return null; }
            return count <= 0 ? null : buffer[..count];
        }
        finally { reading.Release(); }
    }

    public void Dispose()
    {
        stream.Dispose();
        writing.Dispose();
        reading.Dispose();
    }
}
