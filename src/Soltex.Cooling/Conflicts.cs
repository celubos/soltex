using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Xml;

namespace Soltex.Cooling;

public enum ConflictKind { ScheduledTask, RunningApp }

/// <summary>
/// Another program that sets the coolers. While one is found Soltex only reads them, so two programs never fight over
/// the pump and fans. A scheduled task can be turned off from Soltex (<see cref="CanTurnOff"/>); an app has to be closed.
/// </summary>
public sealed record CoolingConflict(ConflictKind Kind, string Id, string Name, string Detail)
{
    public bool CanTurnOff => Kind == ConflictKind.ScheduledTask;
}

/// <summary>Finds programs that set the coolers, and turns off the scheduled ones when the user asks.</summary>
public interface ICoolingConflicts
{
    IReadOnlyList<CoolingConflict> Find();

    /// <summary>Turns a scheduled task off (not deleted, so it can be turned on again). Returns a problem, or null when it worked.</summary>
    string? TurnOff(CoolingConflict conflict);
}

/// <summary>
/// Windows: enabled scheduled tasks that run liquidctl (directly or through a script of theirs that mentions it), and a
/// running NZXT CAM. Tasks are read with schtasks.exe, as the rest of Soltex does; Soltex never starts or calls NZXT software.
/// </summary>
public sealed class WindowsCoolingConflicts : ICoolingConflicts
{
    private static readonly TimeSpan ToolTimeout = TimeSpan.FromSeconds(20);
    private static readonly string[] Scripts = [".ps1", ".cmd", ".bat", ".py", ".vbs", ".js"];
    private const long LargestScript = 256 * 1024;

    public IReadOnlyList<CoolingConflict> Find()
    {
        List<CoolingConflict> found = [];
        foreach (Process process in Process.GetProcesses())
        {
            using (process)
            {
                string name = process.ProcessName;
                if (name.StartsWith("NZXT CAM", StringComparison.OrdinalIgnoreCase) || name.Equals("NZXTCAM", StringComparison.OrdinalIgnoreCase))
                {
                    found.Add(new CoolingConflict(ConflictKind.RunningApp, "app:nzxt-cam", "NZXT CAM", "NZXT CAM is running and sets the same devices. Close it to let Soltex control them."));
                    break;
                }
            }
        }
        (int code, string output) = Run(["/Query", "/XML"]);
        if (code == 0) found.AddRange(ParseTasks(output));
        return found;
    }

    public string? TurnOff(CoolingConflict conflict)
    {
        ArgumentNullException.ThrowIfNull(conflict);
        if (!conflict.CanTurnOff) return "Close " + conflict.Name + " to let Soltex control the coolers.";
        (int code, string output) = Run(["/Change", "/TN", conflict.Id, "/DISABLE"]);
        if (code == 0) return null;
        string reason = output.Trim();
        return "Windows didn't turn off " + conflict.Name + (reason.Length > 0 ? " (" + reason + ")" : "") + ". You can turn it off in Task Scheduler.";
    }

    /// <summary>
    /// Enabled tasks in schtasks' XML listing (each task follows a comment with its path) whose command, arguments or
    /// script mention liquidctl.
    /// </summary>
    internal static IReadOnlyList<CoolingConflict> ParseTasks(string listing, Func<string, string?>? readScript = null)
    {
        readScript ??= ReadScript;
        List<CoolingConflict> found = [];
        int at = 0;
        while ((at = listing.IndexOf("<!--", at, StringComparison.Ordinal)) >= 0)
        {
            int close = listing.IndexOf("-->", at, StringComparison.Ordinal);
            if (close < 0) break;
            string path = listing[(at + 4)..close].Trim();
            int start = listing.IndexOf("<Task", close, StringComparison.Ordinal);
            int end = start < 0 ? -1 : listing.IndexOf("</Task>", start, StringComparison.Ordinal);
            at = close + 3;
            if (start < 0 || end < 0 || !path.StartsWith('\\')) continue;
            string xml = listing[start..(end + 7)];
            if (Inspect(path, xml, readScript) is { } conflict) found.Add(conflict);
            at = end + 7;
        }
        return found;
    }

    private static CoolingConflict? Inspect(string path, string xml, Func<string, string?> readScript)
    {
        XmlDocument document = new() { XmlResolver = null };
        try
        {
            using StringReader text = new(xml);
            using XmlReader reader = XmlReader.Create(text, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            document.Load(reader);
        }
        catch (XmlException) { return null; }
        XmlNamespaceManager names = new(document.NameTable);
        names.AddNamespace("t", "http://schemas.microsoft.com/windows/2004/02/mit/task");
        if (document.SelectSingleNode("/t:Task/t:Settings/t:Enabled", names)?.InnerText.Trim().Equals("false", StringComparison.OrdinalIgnoreCase) == true) return null;
        foreach (XmlNode exec in document.SelectNodes("/t:Task/t:Actions/t:Exec", names)?.Cast<XmlNode>() ?? [])
        {
            string command = exec.SelectSingleNode("t:Command", names)?.InnerText ?? "";
            string arguments = exec.SelectSingleNode("t:Arguments", names)?.InnerText ?? "";
            if (Mentions(command) || Mentions(arguments) || ScriptsIn(command + " " + arguments).Any(script => Mentions(readScript(script))))
            {
                string name = path.TrimStart('\\');
                return new CoolingConflict(ConflictKind.ScheduledTask, path, name,
                    "The scheduled task “" + name + "” runs liquidctl, which sets the same devices. Turn it off to let Soltex control them; it is only turned off, not deleted.");
            }
        }
        return null;
    }

    private static bool Mentions(string? text) => text is not null && text.Contains("liquidctl", StringComparison.OrdinalIgnoreCase);

    /// <summary>Script files (full paths) named in a command line, quoted or not.</summary>
    internal static IEnumerable<string> ScriptsIn(string commandLine)
    {
        List<string> tokens = [];
        StringBuilder token = new();
        bool quoted = false;
        foreach (char c in commandLine)
        {
            if (c == '"') { quoted = !quoted; continue; }
            if (char.IsWhiteSpace(c) && !quoted)
            {
                if (token.Length > 0) tokens.Add(token.ToString());
                token.Clear();
                continue;
            }
            token.Append(c);
        }
        if (token.Length > 0) tokens.Add(token.ToString());
        foreach (string candidate in tokens)
        {
            string expanded = Environment.ExpandEnvironmentVariables(candidate);
            if (Scripts.Any(e => expanded.EndsWith(e, StringComparison.OrdinalIgnoreCase)) && Path.IsPathFullyQualified(expanded)) yield return expanded;
        }
    }

    private static string? ReadScript(string path)
    {
        try
        {
            FileInfo file = new(path);
            if (!file.Exists || file.Length > LargestScript) return null;
            return File.ReadAllText(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    private static (int Code, string Output) Run(IReadOnlyList<string> arguments)
    {
        ProcessStartInfo start = new(Path.Combine(Environment.SystemDirectory, "schtasks.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        try
        {
            using Process process = Process.Start(start) ?? throw new InvalidOperationException("schtasks.exe did not start.");
            Task<string> output = process.StandardOutput.ReadToEndAsync();
            Task<string> error = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(ToolTimeout))
            {
                try { process.Kill(); } catch (InvalidOperationException) { }
                return (-1, "schtasks.exe did not answer.");
            }
            return (process.ExitCode, output.GetAwaiter().GetResult() + error.GetAwaiter().GetResult());
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return (-1, error.Message.ToString(CultureInfo.CurrentCulture));
        }
    }
}
