using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BeagleTerm.SessionServer.LiveUpgrade;

/// <summary>The donor↔adopter conversation, whatever carries it (docs/design/live-upgrade.md §5.2).</summary>
internal interface IHandoverWire : IDisposable
{
    Task SendAsync(string type, object? body, CancellationToken ct);
    Task<JsonObject> ReceiveAsync(CancellationToken ct);
}

internal static class HandoverWire
{
    /// <summary>The <c>--adopt</c> argument of a handover carried by <see cref="PipeHandoverWire"/>: <c>pipe:&lt;name&gt;</c>.</summary>
    internal const string PipePrefix = "pipe:";

    /// <summary>The next document, which must be of <paramref name="type"/>; a <c>fail</c> from the peer throws with its reason.</summary>
    public static async Task<JsonObject> ExpectAsync(this IHandoverWire wire, string type, CancellationToken ct)
    {
        var doc = await wire.ReceiveAsync(ct).ConfigureAwait(false);
        var got = doc["type"]?.GetValue<string>();
        if (got == "fail") throw new HandoverRefusedException(doc["reason"]?.GetValue<string>() ?? "the peer gave up");
        if (got != type) throw new InvalidDataException($"expected '{type}', the peer sent '{got}'");
        return doc;
    }
}

/// <summary>
/// The handover wire when no descriptor has to cross — every terminal lives in the PTY host, so what
/// moves is a manifest naming host sessions and offsets. A named pipe (any OS; current-user-only,
/// and on Windows the client's pid is checked against the successor's), one JSON document per line.
/// </summary>
internal sealed class PipeHandoverWire : IHandoverWire
{
    private readonly PipeStream _pipe;
    private readonly StreamReader _reader;
    private readonly SemaphoreSlim _write = new(1, 1);

    private PipeHandoverWire(PipeStream pipe)
    {
        _pipe = pipe;
        _reader = new StreamReader(pipe, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false, bufferSize: 64 * 1024, leaveOpen: true);
    }

    internal static string NewName() => NewName(BeagleTerm.Utilities.PathSettings.Current);

    /// <summary>A fresh handover endpoint under <paramref name="settings"/>' runtime directory (tests give a private one).</summary>
    internal static string NewName(BeagleTerm.Utilities.PathSettings settings) =>
        BeagleTerm.Utilities.HostPipeEndpoint.For("bt-upgrade-" + Guid.NewGuid().ToString("N")[..16], settings);

    /// <summary>The donor's end: listens on <paramref name="name"/> until the successor connects.</summary>
    internal static NamedPipeServerStream Listen(string name) =>
        new(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    /// <summary>Accepts the successor; null when it never came. On Windows the client must be <paramref name="adopterPid"/> (when known).</summary>
    internal static async Task<PipeHandoverWire?> AcceptAsync(NamedPipeServerStream server, int adopterPid, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try { await server.WaitForConnectionAsync(cts.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return null; }
        if (OperatingSystem.IsWindows()
            && RefusalFor(adopterPid, GetNamedPipeClientProcessId(server.SafePipeHandle, out var clientPid) ? clientPid : null) is { } why)
            throw new HandoverRefusedException(why);
        return new PipeHandoverWire(server);
    }

    /// <summary>Why a client is not the successor, or null to admit it. <paramref name="clientPid"/> is null when Windows does not say.</summary>
    internal static string? RefusalFor(int adopterPid, uint? clientPid) =>
        adopterPid <= 0 || clientPid == (uint)adopterPid ? null
        : clientPid is null ? "the handover pipe's client could not be identified"
        : "the handover pipe was reached by a process that is not the successor";

    /// <summary>The adopter's end.</summary>
    internal static async Task<PipeHandoverWire> ConnectAsync(string name, CancellationToken ct)
    {
        var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(30));
            await client.ConnectAsync(cts.Token).ConfigureAwait(false);
            return new PipeHandoverWire(client);
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task SendAsync(string type, object? body, CancellationToken ct)
    {
        var node = body is null ? new JsonObject() : JsonSerializer.SerializeToNode(body, HandoverManifest.Json)!.AsObject();
        node["type"] = type;
        var line = Encoding.UTF8.GetBytes(node.ToJsonString(HandoverManifest.Json) + "\n");
        await _write.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _pipe.WriteAsync(line, ct).ConfigureAwait(false);
            await _pipe.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _write.Release();
        }
    }

    public async Task<JsonObject> ReceiveAsync(CancellationToken ct)
    {
        var sb = new StringBuilder();
        var one = new char[1];
        // Bounded by hand: a peer that never sends a newline must not grow this without limit.
        while (true)
        {
            var n = await _reader.ReadAsync(one.AsMemory(), ct).ConfigureAwait(false);
            if (n == 0) throw new EndOfStreamException("the handover peer closed the connection");
            if (one[0] == '\n') break;
            sb.Append(one[0]);
            if (sb.Length > HandoverManifestLimits.MaxDocumentChars) throw new InvalidDataException("handover document too large");
        }
        return JsonNode.Parse(sb.ToString())?.AsObject() ?? throw new InvalidDataException("empty handover document");
    }

    public void Dispose()
    {
        _reader.Dispose();
        _pipe.Dispose();
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint clientProcessId);
}

internal static class HandoverManifestLimits
{
    /// <summary>Bounds what a peer can make this process buffer: a manifest is screens of a few dozen KB each.</summary>
    internal const int MaxDocumentChars = 256 * 1024 * 1024;
}
