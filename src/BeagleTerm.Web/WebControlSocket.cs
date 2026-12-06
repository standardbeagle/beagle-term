using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.RemoteAccess;
using BeagleTerm.Utilities;

namespace BeagleTerm.Web;

/// <summary>
/// <c>web.sock</c>: the web host's owner-only control socket (DESIGN.md, "Revocation and listing"), which the
/// desktop window's Settings → Remote access uses. A Unix domain socket in the instance's private runtime
/// directory (<see cref="SocketPathBuilder"/>), mode 0600, so only the user's own processes reach it — the same
/// boundary as the daemon's socket. One JSON request per connection, one JSON line back.
///
/// <list type="bullet">
/// <item><c>{"method":"code.create"}</c> → <c>{code, expiresAt}</c> or <c>{error:"too-many-codes"}</c></item>
/// <item><c>{"method":"devices.connected"}</c> → <c>{connected: {deviceId: sockets}}</c></item>
/// <item><c>{"method":"device.revoke","id":"d_…"}</c> → <c>{revoked: bool, cut: n}</c>: marks the row revoked
/// and closes that device's sockets at once</item>
/// </list>
/// Nothing on it is secret except a fresh pairing code, which only the user's own processes can ask for.
/// </summary>
internal sealed class WebControlSocket : IAsyncDisposable
{

    private readonly Func<JsonElement, Task<object>> _handle;
    private Socket? _listener;
    private CancellationTokenSource? _cts;
    private Task? _accept;

    public WebControlSocket(string path, Func<JsonElement, Task<object>> handle)
    {
        SocketPath = path;
        _handle = handle;
    }

    public string SocketPath { get; }

    public void Start()
    {
        PrivateDirectory.EnsureSocketDirectory(Path.GetDirectoryName(SocketPath)!);
        // Only one web host holds the instance's lock, so a socket file here is a dead host's.
        if (File.Exists(SocketPath)) File.Delete(SocketPath);
        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(SocketPath));
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(SocketPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        listener.Listen(8);
        _listener = listener;
        _cts = new CancellationTokenSource();
        _accept = AcceptLoopAsync(_cts.Token);
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            Socket conn;
            try { conn = await _listener!.AcceptAsync(ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { return; }
            _ = ServeAsync(conn, ct);
        }
    }

    private async Task ServeAsync(Socket conn, CancellationToken ct)
    {
        using var _ = conn;
        try
        {
            await using var stream = new NetworkStream(conn, ownsSocket: false);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var line = await WebControlClient.ReadLineAsync(stream, timeout.Token).ConfigureAwait(false);
            object reply;
            if (line is null) return;
            try
            {
                using var doc = JsonDocument.Parse(line);
                reply = doc.RootElement.ValueKind == JsonValueKind.Object
                    ? await _handle(doc.RootElement.Clone()).ConfigureAwait(false)
                    : new { error = "bad-request" };
            }
            catch (JsonException)
            {
                reply = new { error = "bad-request" };
            }
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(reply) + "\n");
            await stream.WriteAsync(bytes, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            DiagnosticLog.Log($"[WebControl] request failed: {ex.GetType().Name}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts?.Cancel();
        _listener?.Dispose();
        if (_accept is { } a) { try { await a.ConfigureAwait(false); } catch (Exception ex) when (ex is not OutOfMemoryException) { } }
        try { if (File.Exists(SocketPath)) File.Delete(SocketPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
