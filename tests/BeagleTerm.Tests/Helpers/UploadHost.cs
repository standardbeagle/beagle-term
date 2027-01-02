using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty.Transport;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.Terminal;

namespace BeagleTerm.Tests.Helpers;

/// <summary>
/// A host that takes uploads: the session server's own paste and file handlers over a folder, behind a connection a test can cut.
/// <c>/upload</c> is the sum of the two, so no test of it plays either.
/// </summary>
internal sealed class UploadHost : ISessionBridge
{
    private readonly string _folder;
    private readonly ConcurrentQueue<string> _asked = new();

    /// <param name="folder">Where the session server keeps what it takes in.</param>
    /// <param name="cwd">The session's working directory; null when it is not known.</param>
    public UploadHost(string folder, string? cwd = null)
    {
        _folder = folder;
        Paste = NewPaste();
        FileRpc = new FileRpcHandler(_ => cwd) { StagedUploads = id => Paste.StagedUploadOf(id), MakeRoomForUploads = () => Paste.MakeRoom() };
    }

    public PasteRpcHandler Paste { get; private set; }
    public FileRpcHandler FileRpc { get; }

    /// <summary>Every request, in order.</summary>
    public IReadOnlyList<string> Asked => [.. _asked];

    /// <summary>Told of each request before it is served. What it throws is what the caller sees: the request never arrived.</summary>
    public Func<string, Task>? Before { get; set; }

    /// <summary>Told of each request after it was served. What it throws is what the caller sees: the answer was lost.</summary>
    public Func<string, Task>? After { get; set; }

    /// <summary>Methods this host's session server is too old for.</summary>
    public HashSet<string> Unknown { get; } = [];

    /// <summary>Another session server takes over: what the first one knew of its uploads is gone.</summary>
    public void Replace(TimeProvider? time = null) => Paste = NewPaste(time);

    private PasteRpcHandler NewPaste(TimeProvider? time = null) => new(Path.Combine(_folder, "pasted-images"), time);

    /// <summary>What is left of uploads on this host.</summary>
    public string[] Staged => Directory.Exists(Path.Combine(_folder, "pasted-files"))
        ? Directory.GetFiles(Path.Combine(_folder, "pasted-files"), "*", SearchOption.AllDirectories) : [];

    /// <summary>The window's side of it, as a session on this host has it.</summary>
    public ISessionFiles Files => new BridgeFileContext(_ => Task.FromResult<ISessionBridge>(this), () => "sm-1");

    public string Host => "host";
    public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived { add { } remove { } }
    public event EventHandler<TransportDisconnectedEventArgs>? Disconnected { add { } remove { } }

    public async Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        _asked.Enqueue(method);
        if (Before is { } before) await before(method);
        if (Unknown.Contains(method)) return new JsonRpcResponse(1L, null, new JsonRpcError(JsonRpcProtocol.MethodNotFound, "Method not found"));

        using var output = new MemoryStream();
        var client = new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true });
        var request = JsonRpcProtocol.TryParseRequest(
            JsonRpcProtocol.SerializeRequest(1, method, JsonSerializer.SerializeToNode(@params)!.AsObject()))!;
        // A request the daemon has goes on when its caller has gone.
        await (method.StartsWith("paste.", StringComparison.Ordinal)
            ? Paste.HandleAsync(method, client, request, CancellationToken.None)
            : FileRpc.HandleAsync(method, client, request, CancellationToken.None)).WaitAsync(ct);
        if (After is { } after) await after(method);

        var reply = JsonDocument.Parse(output.ToArray()).RootElement.Clone();
        return reply.TryGetProperty("error", out var e)
            ? new JsonRpcResponse(1L, null, new JsonRpcError(e.GetProperty("code").GetInt32(), e.GetProperty("message").GetString()!,
                e.TryGetProperty("data", out var data) ? data : null))
            : new JsonRpcResponse(1L, reply.GetProperty("result"), null);
    }

    public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default) => Task.CompletedTask;

    public void Dispose() { }
}
