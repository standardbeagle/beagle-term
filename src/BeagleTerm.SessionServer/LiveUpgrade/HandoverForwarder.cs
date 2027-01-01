using System.Net.Sockets;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.LiveUpgrade;

/// <summary>
/// Sends one client's request to the daemon that took over, on the socket this daemon gave up, and brings its answer back:
/// the client asked on a connection to the old daemon, whatever its age, and gets the answer it would have had there.
/// One connection per request. The requests of one ordering key are dispatched one after another, so they arrive in order.
///
/// <para>
/// The successor must see the same caller. A terminal proves itself with the token in its request, which goes along
/// unread; a window said it is one on its connection, so this one says it too, with where that window is. A
/// connection that has presented a terminal's token is said to be a terminal's, and never declared a window. Parameters can carry a secret and are never logged.
/// </para>
/// </summary>
internal static class HandoverForwarder
{
    /// <param name="Sent">
    /// False: the request never left, so nothing was done. True with no <paramref name="Reply"/>: it may have been.
    /// </param>
    internal readonly record struct Outcome(bool Sent, JsonRpcResponse? Reply);

    internal static async Task<Outcome> SendAsync(string socketPath, string? keyPath, ServerClient client, JsonRpcRequest request, TimeSpan bound)
    {
        using var cts = new CancellationTokenSource(bound);
        var ct = cts.Token;
        var sent = false;
        try
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), ct).ConfigureAwait(false);
            await using var stream = new NetworkStream(socket, ownsSocket: false);
            using var reader = new StreamReader(stream);
            await using var writer = new StreamWriter(stream) { AutoFlush = true };

            async Task<JsonRpcResponse?> AskAsync(long id, string method, object? parameters)
            {
                await writer.WriteLineAsync(JsonRpcProtocol.SerializeRequest(id, method, parameters).AsMemory(), ct).ConfigureAwait(false);
                while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
                    if (JsonRpcProtocol.TryParseResponse(line) is { } reply && reply.Id is long got && got == id) return reply;
                return null;
            }

            if (keyPath is not null)
            {
                var key = (await File.ReadAllTextAsync(keyPath, ct).ConfigureAwait(false)).Trim();
                if (await AskAsync(1, "auth", new { key }).ConfigureAwait(false) is not { IsError: false }) return new(false, null);
            }
            if (client.IsWindow)
            {
                // Names no earlier connection: all it does is say that a window asks.
                var remote = client.WindowOrigin == WindowOrigin.Remote;
                object window = remote ? new { clientIds = Array.Empty<string>(), window = true, remote = true }
                    : new { clientIds = Array.Empty<string>(), window = true };
                if (await AskAsync(2, SessionServer.ClientSupersedeMethod, window).ConfigureAwait(false) is not { IsError: false }) return new(false, null);
            }
            else if (client.IsProcessCaller)
            {
                if (await AskAsync(2, SessionServer.ClientSupersedeMethod, new { clientIds = Array.Empty<string>(), process = true }).ConfigureAwait(false)
                    is not { IsError: false }) return new(false, null);
            }
            sent = true;
            return new(true, await AskAsync(3, request.Method, request.Params).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException or UnauthorizedAccessException)
        {
            ServerLog.Log($"live-upgrade: {request.Method} was not answered by the new session server ({ex.GetType().Name}; {(sent ? "sent" : "not sent")})");
            return new(sent, null);
        }
    }
}
