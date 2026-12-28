using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using BeagleTerm.Utilities;

namespace BeagleTerm.App.RemoteAccess;

/// <summary>
/// The client side of the web host's owner-only <c>web.sock</c> (<c>src/BeagleTerm.Web/WebControlSocket.cs</c>):
/// one JSON request per connection, one JSON line back. The desktop window uses it for pairing codes and to
/// cut a revoked device's sockets; the web host itself serves it. It lives here, not in the add-on, because
/// the app never references the add-on.
/// </summary>
internal static class WebControlClient
{
    public const string SocketName = "web";
    /// <summary>
    /// The longest answer read. A device list grows with the devices paired, and 4 KB was about fifty; past the
    /// limit an answer is refused as too large (<see cref="AnswerTooLargeException"/>), never read as silence.
    /// </summary>
    internal const int MaxLineBytes = 1024 * 1024;

    /// <summary>This instance's web.sock path.</summary>
    public static string PathFor(PathSettings settings) => SocketPathBuilder.Build(SocketName, settings);

    /// <summary>
    /// The host's answer, or null when nothing is listening or it did not answer. An answer too large to read comes
    /// back as <c>{"error":"too-large","message":…}</c> and is logged: the host answered, and saying it did not would
    /// send the user looking for a host that is running.
    /// </summary>
    public static async Task<JsonElement?> CallAsync(string path, object request, CancellationToken ct)
    {
        if (!File.Exists(path)) return null;
        try
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), timeout.Token).ConfigureAwait(false);
            await using var stream = new NetworkStream(socket, ownsSocket: false);
            await stream.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(request) + "\n"), timeout.Token).ConfigureAwait(false);
            string? line;
            try { line = await ReadLineAsync(stream, timeout.Token).ConfigureAwait(false); }
            catch (AnswerTooLargeException tooLarge)
            {
                DiagnosticLog.Log($"[WebControl] {tooLarge.Message}");
                return JsonSerializer.SerializeToElement(new { error = "too-large", message = tooLarge.Message });
            }
            if (line is null) return null;
            using var doc = JsonDocument.Parse(line);
            return doc.RootElement.Clone();
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or JsonException)
        {
            return null;
        }
    }

    /// <summary>An answer over <see cref="MaxLineBytes"/>.</summary>
    internal sealed class AnswerTooLargeException(int limit) : IOException($"the web host's answer is over {limit} bytes");

    /// <summary>One line of at most <see cref="MaxLineBytes"/>; null when nothing came; too large past the limit.</summary>
    internal static async Task<string?> ReadLineAsync(Stream stream, CancellationToken ct)
    {
        var buffer = new byte[MaxLineBytes];
        var n = 0;
        while (n < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(n), ct).ConfigureAwait(false);
            if (read == 0) break;
            var nl = Array.IndexOf(buffer, (byte)'\n', n, read);
            n += read;
            if (nl >= 0) return Encoding.UTF8.GetString(buffer, 0, nl);
        }
        if (n >= buffer.Length) throw new AnswerTooLargeException(MaxLineBytes);
        return n == 0 ? null : Encoding.UTF8.GetString(buffer, 0, n);
    }
}
