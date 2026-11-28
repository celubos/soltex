using System.ComponentModel;
using System.Diagnostics;
using System.IO;

namespace Soltex.App.Shell;

/// <summary>Installs and removes the cooling helper (the motherboard fan service), each through one Windows permission prompt.</summary>
internal interface ICoolingHelperSetup
{
    /// <summary>True when this copy of Soltex carries the helper (release builds do).</summary>
    bool Available { get; }

    /// <summary>Installs (or updates) and starts the helper. Returns a problem in plain words, or null when it worked.</summary>
    Task<string?> InstallAsync();

    /// <summary>Stops and removes the helper; the BIOS gets the fans back. Returns a problem, or null when it worked.</summary>
    Task<string?> RemoveAsync();
}

/// <summary>
/// Runs <c>CoolingHelper\SoltexCoolingHelper.exe</c> from Soltex's own folder as administrator. The helper copies itself
/// under Program Files, so the service never runs anything from a folder the user can change.
/// </summary>
internal sealed class CoolingHelperSetup : ICoolingHelperSetup
{
    private const int Cancelled = 1223; // ERROR_CANCELLED: the permission prompt was declined

    internal static string HelperPath => Path.Combine(AppContext.BaseDirectory, "CoolingHelper", "SoltexCoolingHelper.exe");

    public bool Available => File.Exists(HelperPath);

    public Task<string?> InstallAsync()
    {
        string app = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "Soltex.exe");
        return RunAsync("--install \"" + app + "\"", "installed");
    }

    public Task<string?> RemoveAsync() => RunAsync("--uninstall", "removed");

    private static Task<string?> RunAsync(string arguments, string done) => Task.Run<string?>(() =>
    {
        if (!File.Exists(HelperPath)) return "This copy of Soltex doesn't include the cooling helper.";
        ProcessStartInfo start = new(HelperPath, arguments) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden };
        try
        {
            using Process? process = Process.Start(start);
            if (process is null) return "The cooling helper didn't start.";
            if (!process.WaitForExit(TimeSpan.FromMinutes(2))) return "The cooling helper didn't finish in time.";
            return process.ExitCode == 0 ? null : $"The cooling helper wasn't {done} (code {process.ExitCode}).";
        }
        catch (Win32Exception error) when (error.NativeErrorCode == Cancelled) { return "Windows didn't get permission, so nothing changed."; }
        catch (Win32Exception error) { return "The cooling helper didn't start: " + error.Message; }
    });
}
