using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Soltex.Cooling.Board;

namespace Soltex.Cooling.Helper;

/// <summary>
/// The Soltex cooling helper. As a Windows service (<c>--service</c>) it drives the motherboard fan headers from the
/// processor temperature and answers Soltex on a local pipe; it gives every header back to the BIOS whenever it stops,
/// and removes itself when Soltex is no longer installed. Soltex runs it elevated for <c>--install</c> and
/// <c>--uninstall</c>; <c>--read</c> prints one reading (for checks).
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        try
        {
            return args switch
            {
                ["--service"] => NativeService.RunService(Serve),
                ["--install", string app] => Installer.Install(app),
                ["--uninstall"] => Installer.Uninstall(),
                ["--read"] => ReadOnce(),
                _ => Usage()
            };
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException or System.ComponentModel.Win32Exception or TimeoutException or InvalidOperationException)
        {
            Console.Error.WriteLine(error.Message);
            HelperLog.Write("Failed: " + error.Message);
            return 1;
        }
    }

    private static int Usage()
    {
        Console.Error.WriteLine("SoltexCoolingHelper --install <path to Soltex.exe> | --uninstall | --read   (run by Soltex, as administrator)");
        return 2;
    }

    internal static string Version =>
        typeof(Program).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion.Split('+')[0] ?? "0";

    /// <summary>The service's work: a step every two seconds until stopped; the headers go back to the BIOS on the way out.</summary>
    private static void Serve(CancellationToken stop)
    {
        HelperLog.Write("Started " + Version + ".");
        using LhmBoardHardware hardware = new();
        using BoardController controller = new(hardware, Version);
        controller.Configure(HelperFiles.LoadConfig());
        BoardPipeServer server = new(controller, HelperFiles.SaveConfig);
        server.Start();
        DateTime nextCheck = DateTime.UtcNow;
        int missing = 0;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                try { controller.Step(); }
                catch (Exception error) when (error is not OutOfMemoryException) { HelperLog.Write("Step failed: " + error.Message); }
                if (DateTime.UtcNow >= nextCheck)
                {
                    nextCheck = DateTime.UtcNow.AddMinutes(5);
                    // Soltex was uninstalled without removing the helper: give the fans back and remove it after two checks.
                    missing = HelperFiles.SoltexStillInstalled() ? 0 : missing + 1;
                    if (missing >= 2)
                    {
                        HelperLog.Write("Soltex is no longer installed; removing the helper.");
                        controller.ReleaseAll();
                        Installer.RemoveSelf();
                        break;
                    }
                }
                stop.WaitHandle.WaitOne(TimeSpan.FromSeconds(2));
            }
        }
        finally
        {
            controller.ReleaseAll();
            server.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(3), CancellationToken.None);
            HelperLog.Write("Stopped; the BIOS controls the fans.");
        }
    }

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    /// <summary>One reading as JSON, touching nothing.</summary>
    private static int ReadOnce()
    {
        using LhmBoardHardware hardware = new();
        BoardSample sample = hardware.Read();
        Thread.Sleep(1200);
        sample = hardware.Read();
        Console.WriteLine(JsonSerializer.Serialize(sample, Indented));
        return 0;
    }
}

/// <summary>Where the installed helper and its settings live. The settings folder is writable only by the system and administrators.</summary>
internal static class HelperFiles
{
    public static string ProgramFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Soltex", "CoolingHelper");
    public static string Executable => Path.Combine(ProgramFolder, "SoltexCoolingHelper.exe");
    public static string DataFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Soltex", "CoolingHelper");
    private static string ConfigFile => Path.Combine(DataFolder, "config.json");
    private static string InstallFile => Path.Combine(DataFolder, "install.json");

    private sealed record InstallRecord(string AppPath);

    public static BoardConfig LoadConfig()
    {
        try { return (JsonSerializer.Deserialize<BoardConfig>(File.ReadAllText(ConfigFile)) ?? BoardConfig.Off).Normalize(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return BoardConfig.Off; }
    }

    public static void SaveConfig(BoardConfig config) => WriteProtected(ConfigFile, JsonSerializer.Serialize(config));

    public static void SaveInstall(string appPath) => WriteProtected(InstallFile, JsonSerializer.Serialize(new InstallRecord(appPath)));

    /// <summary>True while the Soltex.exe that installed the helper is still there (or when that can't be told).</summary>
    public static bool SoltexStillInstalled()
    {
        try
        {
            InstallRecord? record = JsonSerializer.Deserialize<InstallRecord>(File.ReadAllText(InstallFile));
            return record is null || string.IsNullOrWhiteSpace(record.AppPath) || File.Exists(record.AppPath);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return true; }
    }

    /// <summary>Creates the settings folder (or takes it back) so only the system and administrators can change it.</summary>
    public static void ProtectDataFolder()
    {
        DirectoryInfo folder = Directory.CreateDirectory(DataFolder);
        DirectorySecurity security = new();
        security.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (WellKnownSidType sid in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid, null), FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        folder.SetAccessControl(security);
    }

    private static void WriteProtected(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + ".new";
        File.WriteAllText(temporary, text);
        File.Move(temporary, path, overwrite: true);
    }
}

/// <summary>A short log next to the settings, for when something goes wrong. Kept under 256 KB.</summary>
internal static class HelperLog
{
    private static readonly Lock Gate = new();

    public static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                string path = Path.Combine(HelperFiles.DataFolder, "helper.log");
                if (!Directory.Exists(HelperFiles.DataFolder)) return;
                FileInfo file = new(path);
                if (file.Exists && file.Length > 256 * 1024) File.Move(path, path + ".old", overwrite: true);
                File.AppendAllText(path, DateTimeOffset.Now.ToString("u", System.Globalization.CultureInfo.InvariantCulture) + "  " + message + Environment.NewLine);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}

/// <summary>Install and removal, run elevated by Soltex (and by its uninstaller).</summary>
internal static partial class Installer
{
    private static bool Elevated()
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    /// <summary>Copies this helper under Program Files, registers it as a service that starts with Windows, and starts it.</summary>
    public static int Install(string appPath)
    {
        if (!Elevated()) { Console.Error.WriteLine("Run as administrator."); return 5; }
        if (!Path.IsPathFullyQualified(appPath) || !File.Exists(appPath) || !string.Equals(Path.GetFileName(appPath), "Soltex.exe", StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine("The path must name an installed Soltex.exe.");
            return 2;
        }
        string source = Environment.ProcessPath ?? throw new InvalidOperationException("The helper's own path is unknown.");
        if (NativeService.Exists()) NativeService.Stop();
        Directory.CreateDirectory(HelperFiles.ProgramFolder);
        if (!string.Equals(Path.GetFullPath(source), Path.GetFullPath(HelperFiles.Executable), StringComparison.OrdinalIgnoreCase))
        {
            File.Copy(source, HelperFiles.Executable, overwrite: true);
            string notices = Path.Combine(Path.GetDirectoryName(source)!, "THIRD-PARTY-NOTICES.txt");
            if (File.Exists(notices)) File.Copy(notices, Path.Combine(HelperFiles.ProgramFolder, "THIRD-PARTY-NOTICES.txt"), overwrite: true);
        }
        HelperFiles.ProtectDataFolder();
        HelperFiles.SaveInstall(Path.GetFullPath(appPath));
        NativeService.Register("\"" + HelperFiles.Executable + "\" --service");
        NativeService.Start();
        HelperLog.Write("Installed for " + appPath + ".");
        return 0;
    }

    /// <summary>Stops the service (the BIOS gets the fans back), removes it and deletes its files and settings.</summary>
    public static int Uninstall()
    {
        if (!Elevated()) { Console.Error.WriteLine("Run as administrator."); return 5; }
        if (NativeService.Exists())
        {
            NativeService.Stop();
            NativeService.Delete();
        }
        DeleteFolder(HelperFiles.DataFolder);
        DeleteFolder(HelperFiles.ProgramFolder);
        string parent = Path.GetDirectoryName(HelperFiles.ProgramFolder)!;
        if (Directory.Exists(parent) && !Directory.EnumerateFileSystemEntries(parent).Any()) Directory.Delete(parent);
        return 0;
    }

    /// <summary>From inside the running service: unregister, delete the settings, and delete the program files at the next restart.</summary>
    public static void RemoveSelf()
    {
        try { NativeService.Delete(); }
        catch (System.ComponentModel.Win32Exception error) { HelperLog.Write("Could not remove the service: " + error.Message); }
        DeleteFolder(HelperFiles.DataFolder);
        DeleteFolder(HelperFiles.ProgramFolder);
    }

    /// <summary>Deletes a folder; files in use (the running helper) are deleted at the next restart.</summary>
    private static void DeleteFolder(string folder)
    {
        if (!Directory.Exists(folder)) return;
        foreach (string file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
        {
            try { File.Delete(file); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { MoveFileExW(file, null, 4); } // MOVEFILE_DELAY_UNTIL_REBOOT
        }
        try { Directory.Delete(folder, recursive: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { MoveFileExW(folder, null, 4); }
    }

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool MoveFileExW(string existing, string? replacement, uint flags);
}
