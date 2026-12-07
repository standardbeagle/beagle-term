using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BeagleTerm.SessionServer.LiveUpgrade;

/// <summary>
/// The wire between a donor and its adopter (docs/design/live-upgrade.md §5.2): a connected
/// <c>SOCK_SEQPACKET</c> Unix socket, so every message keeps its boundary and the descriptors of an
/// <c>fds</c> message can never be read as part of another. A JSON document larger than one datagram
/// is sent in parts (<c>{"part": "...", "more": true}</c>); the last part has <c>more: false</c>.
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed class HandoverChannel : IDisposable
{
    private const int PartChars = 48 * 1024;
    private const int MaxMessageBytes = 256 * 1024;
    /// <summary>Bounds what a peer can make this process buffer: a manifest is screens of a few dozen KB each.</summary>
    internal const int MaxDocumentChars = 256 * 1024 * 1024;

    private readonly Socket _socket;
    private readonly byte[] _receive = new byte[MaxMessageBytes];

    public HandoverChannel(Socket socket)
    {
        _socket = socket;
        try
        {
            _socket.SendBufferSize = 1024 * 1024;
            _socket.ReceiveBufferSize = 1024 * 1024;
        }
        catch (SocketException) { /* the kernel's caps apply; parts stay small enough either way */ }
    }

    internal int Fd => (int)_socket.SafeHandle.DangerousGetHandle();

    internal static Socket NewSocket() => new(AddressFamily.Unix, SocketType.Seqpacket, ProtocolType.Unspecified);

    public async Task SendAsync(string type, object? body, CancellationToken ct)
    {
        var node = body is null ? new JsonObject() : JsonSerializer.SerializeToNode(body, HandoverManifest.Json)!.AsObject();
        node["type"] = type;
        var text = node.ToJsonString(HandoverManifest.Json);
        for (var offset = 0; offset < text.Length || offset == 0; offset += PartChars)
        {
            var length = Math.Min(PartChars, text.Length - offset);
            var more = offset + length < text.Length;
            var part = new JsonObject { ["part"] = text.Substring(offset, length), ["more"] = more }.ToJsonString();
            await _socket.SendAsync(Encoding.UTF8.GetBytes(part), SocketFlags.None, ct).ConfigureAwait(false);
            if (!more) break;
        }
    }

    /// <summary>The next document, or throws <see cref="EndOfStreamException"/> when the peer has gone.</summary>
    public async Task<JsonObject> ReceiveAsync(CancellationToken ct)
    {
        var text = new StringBuilder();
        while (true)
        {
            var n = await _socket.ReceiveAsync(_receive, SocketFlags.None, ct).ConfigureAwait(false);
            if (n == 0) throw new EndOfStreamException("the handover peer closed the connection");
            var part = JsonNode.Parse(Encoding.UTF8.GetString(_receive, 0, n))?.AsObject()
                ?? throw new InvalidDataException("empty handover message");
            text.Append(part["part"]?.GetValue<string>());
            if (text.Length > MaxDocumentChars) throw new InvalidDataException("handover document too large");
            if (part["more"]?.GetValue<bool>() != true) break;
        }
        return JsonNode.Parse(text.ToString())?.AsObject() ?? throw new InvalidDataException("empty handover document");
    }

    /// <summary>The next document, which must be of <paramref name="type"/>; a <c>fail</c> from the peer throws with its reason.</summary>
    public async Task<JsonObject> ExpectAsync(string type, CancellationToken ct)
    {
        var doc = await ReceiveAsync(ct).ConfigureAwait(false);
        var got = doc["type"]?.GetValue<string>();
        if (got == "fail") throw new HandoverRefusedException(doc["reason"]?.GetValue<string>() ?? "the peer gave up");
        if (got != type) throw new InvalidDataException($"expected '{type}', the peer sent '{got}'");
        return doc;
    }

    /// <summary>Sends descriptors in batches of <see cref="UnixHandles.MaxFdsPerMessage"/>.</summary>
    public void SendFds(IReadOnlyList<int> fds)
    {
        for (var i = 0; i < fds.Count; i += UnixHandles.MaxFdsPerMessage)
            UnixHandles.SendFds(Fd, fds.Skip(i).Take(UnixHandles.MaxFdsPerMessage).ToArray(), WaitWritable);
    }

    /// <summary>Receives <paramref name="count"/> descriptors; on any failure closes those already received.</summary>
    public int[] ReceiveFds(int count)
    {
        var all = new List<int>(count);
        try
        {
            while (all.Count < count)
                all.AddRange(UnixHandles.ReceiveFds(Fd, Math.Min(UnixHandles.MaxFdsPerMessage, count - all.Count), WaitReadable));
            return all.ToArray();
        }
        catch
        {
            foreach (var fd in all) UnixHandles.close(fd);
            throw;
        }
    }

    private void WaitReadable()
    {
        if (!_socket.Poll(TimeSpan.FromSeconds(30), SelectMode.SelectRead))
            throw new TimeoutException("the handover peer sent no descriptors within 30s");
    }

    private void WaitWritable()
    {
        if (!_socket.Poll(TimeSpan.FromSeconds(30), SelectMode.SelectWrite))
            throw new TimeoutException("the handover peer took no descriptors within 30s");
    }

    public void Dispose()
    {
        try { _socket.Shutdown(SocketShutdown.Both); } catch { }
        _socket.Dispose();
    }
}

/// <summary>The other side said no (a format it cannot read, a manifest it cannot adopt).</summary>
internal sealed class HandoverRefusedException(string reason) : Exception(reason);
