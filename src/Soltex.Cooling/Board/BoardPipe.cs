using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace Soltex.Cooling.Board;

/// <summary>A request to the cooling helper: "read" (the latest reading) or "configure" (a new <see cref="BoardConfig"/>).</summary>
public sealed record BoardRequest(string Op, BoardConfig? Config = null);

public sealed record BoardResponse(bool Ok, BoardReading? Reading = null, string? Error = null);

/// <summary>The cooling helper's pipe: one JSON line in, one JSON line out, per connection.</summary>
public static class BoardPipe
{
    public const string Name = "Soltex.CoolingHelper.v1";
    /// <summary>The longest request accepted; a curve and a few header ids fit many times over.</summary>
    public const int MaximumMessage = 64 * 1024;

    internal static readonly JsonSerializerOptions Json = new() { MaxDepth = 16 };

    /// <summary>
    /// Who may connect: the local system and administrators fully, people signed in at this PC (not over the network) to
    /// read and write. Anything they can ask is inside the helper's safety limits.
    /// </summary>
    public static PipeSecurity HelperSecurity()
    {
        PipeSecurity security = new();
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        return security;
    }

    /// <summary>Only the current user (tests).</summary>
    public static PipeSecurity CurrentUserSecurity()
    {
        PipeSecurity security = new();
        using WindowsIdentity me = WindowsIdentity.GetCurrent();
        security.AddAccessRule(new PipeAccessRule(me.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        return security;
    }

    internal static async Task<string?> ReadLineAsync(Stream stream, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[4096];
        using MemoryStream line = new();
        while (true)
        {
            int count = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (count == 0) return line.Length == 0 ? null : Encoding.UTF8.GetString(line.ToArray());
            int end = Array.IndexOf(buffer, (byte)'\n', 0, count);
            line.Write(buffer, 0, end < 0 ? count : end);
            if (line.Length > MaximumMessage) throw new InvalidDataException("The message is too long.");
            if (end >= 0) return Encoding.UTF8.GetString(line.ToArray());
        }
    }

    internal static async Task WriteLineAsync(Stream stream, string text, CancellationToken cancellationToken)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text + "\n");
        await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>The helper's side of the pipe. Each connection gets one answer; nothing a client sends reaches the hardware unchecked.</summary>
public sealed class BoardPipeServer : IAsyncDisposable
{
    private readonly BoardController controller;
    private readonly Action<BoardConfig> save;
    private readonly string name;
    private readonly PipeSecurity security;
    private readonly CancellationTokenSource stop = new();
    private Task? loop;

    public BoardPipeServer(BoardController controller, Action<BoardConfig> save, string? name = null, PipeSecurity? security = null)
    {
        this.controller = controller ?? throw new ArgumentNullException(nameof(controller));
        this.save = save ?? throw new ArgumentNullException(nameof(save));
        this.name = name ?? BoardPipe.Name;
        this.security = security ?? BoardPipe.HelperSecurity();
    }

    public void Start() => loop ??= Task.Run(AcceptAsync);

    private async Task AcceptAsync()
    {
        while (!stop.IsCancellationRequested)
        {
            NamedPipeServerStream pipe;
            try
            {
                pipe = NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 4, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, security);
            }
            catch (IOException)
            {
                // All instances busy: wait a moment.
                try { await Task.Delay(200, stop.Token).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
                continue;
            }
            try { await pipe.WaitForConnectionAsync(stop.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { await pipe.DisposeAsync().ConfigureAwait(false); break; }
            catch (IOException) { await pipe.DisposeAsync().ConfigureAwait(false); continue; }
            _ = Task.Run(() => ServeAsync(pipe));
        }
    }

    private async Task ServeAsync(NamedPipeServerStream pipe)
    {
        await using (pipe.ConfigureAwait(false))
        {
            using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            limit.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                string? line = await BoardPipe.ReadLineAsync(pipe, limit.Token).ConfigureAwait(false);
                BoardResponse response = Handle(line);
                await BoardPipe.WriteLineAsync(pipe, JsonSerializer.Serialize(response, BoardPipe.Json), limit.Token).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or OperationCanceledException or InvalidDataException or ObjectDisposedException)
            {
                System.Diagnostics.Trace.WriteLine("A cooling helper request failed: " + error.Message);
            }
        }
    }

    internal BoardResponse Handle(string? line)
    {
        if (line is null) return new BoardResponse(false, Error: "Empty request.");
        BoardRequest? request;
        try { request = JsonSerializer.Deserialize<BoardRequest>(line, BoardPipe.Json); }
        catch (JsonException) { return new BoardResponse(false, Error: "Unreadable request."); }
        switch (request?.Op)
        {
            case "read":
                return new BoardResponse(true, controller.Reading);
            case "configure" when request.Config is { } config:
                BoardConfig normalized = config.Normalize();
                controller.Configure(normalized);
                save(normalized);
                return new BoardResponse(true, controller.Reading);
            default:
                return new BoardResponse(false, Error: "Unknown request.");
        }
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync().ConfigureAwait(false);
        if (loop is not null)
        {
            try { await loop.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); }
            catch (TimeoutException) { }
        }
        stop.Dispose();
    }
}

public enum HelperState
{
    /// <summary>The cooling helper isn't installed.</summary>
    NotInstalled,
    /// <summary>Installed, but its pipe doesn't answer (stopping, starting or failed).</summary>
    NotAnswering,
    Running
}

/// <summary>Soltex's side: talks to the helper, unelevated.</summary>
public interface IBoardLink
{
    HelperState State { get; }

    /// <summary>The helper's latest reading, or null when it doesn't answer.</summary>
    Task<BoardReading?> ReadAsync(CancellationToken cancellationToken);

    /// <summary>Hands the helper a new config; false when it doesn't answer.</summary>
    Task<bool> ConfigureAsync(BoardConfig config, CancellationToken cancellationToken);
}

public sealed class BoardPipeClient(string? name = null, Func<bool>? installed = null) : IBoardLink
{
    /// <summary>The helper's Windows service name.</summary>
    public const string ServiceName = "SoltexCoolingHelper";
    private readonly string pipe = name ?? BoardPipe.Name;
    private readonly Func<bool> isInstalled = installed ?? ServiceInstalled;

    public HelperState State { get; private set; } = HelperState.NotInstalled;

    /// <summary>True when the helper's service is registered (users may read the service list).</summary>
    public static bool ServiceInstalled()
    {
        try
        {
            using Microsoft.Win32.RegistryKey? key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + ServiceName);
            return key is not null;
        }
        catch (Exception error) when (error is System.Security.SecurityException or UnauthorizedAccessException or IOException) { return false; }
    }

    public async Task<BoardReading?> ReadAsync(CancellationToken cancellationToken) =>
        (await SendAsync(new BoardRequest("read"), cancellationToken).ConfigureAwait(false))?.Reading;

    public async Task<bool> ConfigureAsync(BoardConfig config, CancellationToken cancellationToken) =>
        (await SendAsync(new BoardRequest("configure", config), cancellationToken).ConfigureAwait(false))?.Ok == true;

    private async Task<BoardResponse?> SendAsync(BoardRequest request, CancellationToken cancellationToken)
    {
        try
        {
            await using NamedPipeClientStream client = new(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous);
            using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeSpan.FromSeconds(3));
            await client.ConnectAsync(limit.Token).ConfigureAwait(false);
            await BoardPipe.WriteLineAsync(client, JsonSerializer.Serialize(request, BoardPipe.Json), limit.Token).ConfigureAwait(false);
            string? line = await BoardPipe.ReadLineAsync(client, limit.Token).ConfigureAwait(false);
            BoardResponse? response = line is null ? null : JsonSerializer.Deserialize<BoardResponse>(line, BoardPipe.Json);
            State = HelperState.Running;
            return response;
        }
        catch (Exception error) when (error is IOException or TimeoutException or OperationCanceledException or JsonException or UnauthorizedAccessException or InvalidDataException)
        {
            if (cancellationToken.IsCancellationRequested) throw;
            State = isInstalled() ? HelperState.NotAnswering : HelperState.NotInstalled;
            return null;
        }
    }
}
