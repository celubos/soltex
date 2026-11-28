using System.ComponentModel;
using System.Runtime.InteropServices;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace Soltex.Cooling.Helper;

/// <summary>The Service Control Manager, called directly (no service package needed): run as a service, install, remove.</summary>
internal static unsafe partial class NativeService
{
    public const string Name = Board.BoardPipeClient.ServiceName;
    public const string DisplayName = "Soltex cooling helper";
    public const string Description = "Drives the motherboard fan headers from the processor temperature for Soltex. When it stops, the BIOS controls the fans again.";

    private const uint OwnProcess = 0x10, AutoStart = 2, ErrorNormal = 1, NoChange = 0xFFFFFFFF;
    private const uint ManagerAll = 0xF003F, ServiceAll = 0xF01FF;
    private const uint Stopped = 1, StartPending = 2, StopPending = 3, Running = 4;
    private const uint AcceptStop = 0x1, AcceptShutdown = 0x4;
    private const uint ControlStop = 1, ControlInterrogate = 4, ControlShutdown = 5;
    private const int ErrorServiceDoesNotExist = 1060, ErrorServiceExists = 1073, ErrorServiceNotActive = 1062, ErrorServiceAlreadyRunning = 1056;

    // ---- running as a service ----

    private static Action<CancellationToken>? work;
    private static readonly CancellationTokenSource stopping = new();
    private static IntPtr statusHandle;
    private static ServiceStatus status;

    /// <summary>Runs <paramref name="body"/> as the service until the SCM stops it. Returns when the service has stopped.</summary>
    public static int RunService(Action<CancellationToken> body)
    {
        work = body;
        IntPtr name = Marshal.StringToHGlobalUni(Name);
        try
        {
            ServiceTableEntry* table = stackalloc ServiceTableEntry[2];
            table[0] = new ServiceTableEntry { Name = name, Proc = (IntPtr)(delegate* unmanaged<uint, IntPtr, void>)&ServiceMain };
            table[1] = default;
            if (!StartServiceCtrlDispatcherW(table)) return Marshal.GetLastPInvokeError();
            return 0;
        }
        finally { Marshal.FreeHGlobal(name); }
    }

    [UnmanagedCallersOnly]
    private static void ServiceMain(uint argc, IntPtr argv)
    {
        statusHandle = RegisterServiceCtrlHandlerExW(Name, &Handler, IntPtr.Zero);
        if (statusHandle == IntPtr.Zero) return;
        Report(StartPending, 0, 5000);
        Report(Running, AcceptStop | AcceptShutdown, 0);
        try { work?.Invoke(stopping.Token); }
        catch (Exception error) when (error is not OutOfMemoryException) { HelperLog.Write("The helper stopped after an error: " + error); }
        Report(Stopped, 0, 0);
    }

    [UnmanagedCallersOnly]
    private static uint Handler(uint control, uint eventType, IntPtr eventData, IntPtr context)
    {
        switch (control)
        {
            case ControlStop or ControlShutdown:
                Report(StopPending, 0, 15000);
                stopping.Cancel();
                return 0;
            case ControlInterrogate:
                return 0;
            default:
                return 120; // ERROR_CALL_NOT_IMPLEMENTED
        }
    }

    private static void Report(uint state, uint accepted, uint waitHint)
    {
        status.ServiceType = OwnProcess;
        status.CurrentState = state;
        status.ControlsAccepted = accepted;
        status.Win32ExitCode = 0;
        status.WaitHint = waitHint;
        status.CheckPoint = state is StartPending or StopPending ? status.CheckPoint + 1 : 0;
        fixed (ServiceStatus* pointer = &status) SetServiceStatus(statusHandle, pointer);
    }

    // ---- install and remove ----

    /// <summary>True when the service is registered.</summary>
    public static bool Exists()
    {
        using Handle manager = OpenManager();
        using Handle service = new(OpenServiceW(manager.Value, Name, 0x0004)); // SERVICE_QUERY_STATUS
        return service.Value != IntPtr.Zero;
    }

    /// <summary>Registers the service (or points the existing one at <paramref name="command"/>), with restart on failure.</summary>
    public static void Register(string command)
    {
        using Handle manager = OpenManager();
        Handle service = new(CreateServiceW(manager.Value, Name, DisplayName, ServiceAll, OwnProcess, AutoStart, ErrorNormal, command, null, IntPtr.Zero, null, null, null));
        if (service.Value == IntPtr.Zero)
        {
            int error = Marshal.GetLastPInvokeError();
            if (error != ErrorServiceExists) throw new Win32Exception(error, "The cooling helper service could not be registered.");
            service = new Handle(OpenServiceW(manager.Value, Name, ServiceAll));
            if (service.Value == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastPInvokeError(), "The cooling helper service could not be opened.");
            if (!ChangeServiceConfigW(service.Value, OwnProcess, AutoStart, ErrorNormal, command, null, IntPtr.Zero, null, null, null, DisplayName))
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "The cooling helper service could not be updated.");
        }
        using (service)
        {
            IntPtr text = Marshal.StringToHGlobalUni(Description);
            try
            {
                ServiceDescription description = new() { Text = text };
                ChangeServiceConfig2W(service.Value, 1, &description);
            }
            finally { Marshal.FreeHGlobal(text); }
            // Restart after 5 seconds, three times; the count resets after a day.
            ScAction* actions = stackalloc ScAction[3];
            for (int i = 0; i < 3; i++) actions[i] = new ScAction { Type = 1, Delay = 5000 };
            FailureActions failure = new() { ResetPeriod = 86400, Count = 3, Actions = (IntPtr)actions };
            ChangeServiceConfig2W(service.Value, 2, &failure);
        }
    }

    public static void Start()
    {
        using Handle manager = OpenManager();
        using Handle service = new(OpenServiceW(manager.Value, Name, ServiceAll));
        if (service.Value == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastPInvokeError(), "The cooling helper service could not be opened.");
        if (!StartServiceW(service.Value, 0, IntPtr.Zero) && Marshal.GetLastPInvokeError() is var error && error != ErrorServiceAlreadyRunning)
            throw new Win32Exception(error, "The cooling helper service did not start.");
        WaitFor(service.Value, Running, TimeSpan.FromSeconds(20));
    }

    /// <summary>Stops the service (it gives the headers back to the BIOS as it stops) and waits for it.</summary>
    public static void Stop()
    {
        using Handle manager = OpenManager();
        using Handle service = new(OpenServiceW(manager.Value, Name, ServiceAll));
        if (service.Value == IntPtr.Zero) return;
        ServiceStatus current;
        if (!ControlService(service.Value, ControlStop, &current) && Marshal.GetLastPInvokeError() is var error && error != ErrorServiceNotActive)
            throw new Win32Exception(error, "The cooling helper service did not stop.");
        WaitFor(service.Value, Stopped, TimeSpan.FromSeconds(30));
    }

    /// <summary>Removes the registration; a running service is removed once it stops.</summary>
    public static void Delete()
    {
        using Handle manager = OpenManager();
        using Handle service = new(OpenServiceW(manager.Value, Name, 0x10000)); // DELETE
        if (service.Value == IntPtr.Zero)
        {
            if (Marshal.GetLastPInvokeError() == ErrorServiceDoesNotExist) return;
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "The cooling helper service could not be opened for removal.");
        }
        if (!DeleteService(service.Value) && Marshal.GetLastPInvokeError() != 1072) // ERROR_SERVICE_MARKED_FOR_DELETE
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "The cooling helper service could not be removed.");
    }

    private static void WaitFor(IntPtr service, uint state, TimeSpan timeout)
    {
        DateTime until = DateTime.UtcNow + timeout;
        ServiceStatus current;
        while (DateTime.UtcNow < until)
        {
            if (!QueryServiceStatus(service, &current)) return;
            if (current.CurrentState == state) return;
            Thread.Sleep(250);
        }
        throw new TimeoutException("The cooling helper service did not " + (state == Running ? "start" : "stop") + " in time.");
    }

    private static Handle OpenManager()
    {
        Handle manager = new(OpenSCManagerW(null, null, ManagerAll));
        if (manager.Value == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastPInvokeError(), "The Service Control Manager could not be opened.");
        return manager;
    }

    private readonly struct Handle(IntPtr value) : IDisposable
    {
        public IntPtr Value { get; } = value;
        public void Dispose() { if (Value != IntPtr.Zero) CloseServiceHandle(Value); }
    }

    [StructLayout(LayoutKind.Sequential)] private struct ServiceTableEntry { public IntPtr Name; public IntPtr Proc; }
    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public uint ServiceType, CurrentState, ControlsAccepted, Win32ExitCode, ServiceSpecificExitCode, CheckPoint, WaitHint;
    }
    [StructLayout(LayoutKind.Sequential)] private struct ServiceDescription { public IntPtr Text; }
    [StructLayout(LayoutKind.Sequential)] private struct ScAction { public int Type; public uint Delay; }
    [StructLayout(LayoutKind.Sequential)]
    private struct FailureActions { public uint ResetPeriod; public IntPtr RebootMessage; public IntPtr Command; public uint Count; public IntPtr Actions; }

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool StartServiceCtrlDispatcherW(ServiceTableEntry* table);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr RegisterServiceCtrlHandlerExW(string name, delegate* unmanaged<uint, uint, IntPtr, IntPtr, uint> handler, IntPtr context);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetServiceStatus(IntPtr handle, ServiceStatus* status);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr OpenSCManagerW(string? machine, string? database, uint access);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr CreateServiceW(IntPtr manager, string name, string display, uint access, uint type, uint start, uint errorControl,
        string binaryPath, string? loadOrderGroup, IntPtr tagId, string? dependencies, string? account, string? password);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr OpenServiceW(IntPtr manager, string name, uint access);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ChangeServiceConfigW(IntPtr service, uint type, uint start, uint errorControl, string? binaryPath, string? loadOrderGroup,
        IntPtr tagId, string? dependencies, string? account, string? password, string? display);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ChangeServiceConfig2W(IntPtr service, uint level, void* info);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool StartServiceW(IntPtr service, uint argc, IntPtr argv);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ControlService(IntPtr service, uint control, ServiceStatus* status);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryServiceStatus(IntPtr service, ServiceStatus* status);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteService(IntPtr service);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseServiceHandle(IntPtr handle);
}
