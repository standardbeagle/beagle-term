using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using BeagleTerm.PowerShell;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// A loopback HTTP endpoint for file previews. The packaged window loads its page through a custom
/// scheme, and that channel can return only a whole body: no status, no headers, so no
/// <c>Range</c>, so a video could neither seek nor exceed the whole-file cap. And it is answered on the
/// window's UI thread, synchronously, so a file read from a remote host froze the whole window until
/// it arrived. Previews are therefore served from here, asynchronously, where
/// <see cref="ViewFileServer"/> can answer ranges with 206.
///
/// It serves one thing, /session-file, and only to a caller that holds this run's token: the token is
/// the first path segment (<c>/m/&lt;token&gt;/session-file?...</c>), is minted at random per process,
/// and is handed to the window in the <c>view:info</c> reply — a local process that merely scans ports
/// finds nothing to read. The Host header must be this listener's own (DNS rebinding), only GET is
/// answered, and the listener binds loopback. It starts on first use, so a session that never opens a
/// file opens no port.
/// </summary>
internal sealed class MediaServer : IDisposable
{
    private readonly ViewFileServer _files;
    private readonly SessionContextManager _contexts;
    /// <summary>The listener that is bound; null until one is. A failed <c>Start</c> closes its listener for good on Linux.</summary>
    private HttpListener? _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly byte[] _token = RandomNumberGenerator.GetBytes(24);
    private readonly string _tokenText;
    private readonly object _lock = new();
    private int _port;
    private bool _started;
    private bool _disposed;

    public MediaServer(ViewFileServer files, SessionContextManager contexts)
    {
        _files = files;
        _contexts = contexts;
        _tokenText = Convert.ToHexString(_token).ToLowerInvariant();
    }

    /// <summary>
    /// The URL a viewer loads <paramref name="path"/> from — on the session's host, or locally when
    /// <paramref name="sessionId"/> is null — or null if the server cannot start.
    /// </summary>
    public string? UrlFor(string path, string? sessionId)
    {
        if (!EnsureStarted()) return null;
        var url = $"http://127.0.0.1:{_port}/m/{_tokenText}/session-file?path={Uri.EscapeDataString(path)}";
        return sessionId is null ? url : $"{url}&session={Uri.EscapeDataString(sessionId)}";
    }

    /// <summary>Picks the port to try next. A test hands back one that is taken.</summary>
    internal Func<int> ChoosePort { get; init; } = FreePort;

    private bool EnsureStarted()
    {
        lock (_lock)
        {
            if (_disposed) return false;
            if (_started) return true;
            for (var attempt = 0; attempt < 8; attempt++)
            {
                var port = ChoosePort();
                var listener = new HttpListener();
                listener.Prefixes.Add($"http://127.0.0.1:{port}/");
                try
                {
                    listener.Start();
                }
                catch (HttpListenerException)
                {
                    // The port was taken between choosing it and binding it: choose again, with a new listener.
                    listener.Close();
                    continue;
                }
                _port = port;
                _listener = listener;
                _started = true;
                _ = Task.Run(() => AcceptLoopAsync(listener, _cts.Token));
                return true;
            }
            return false;
        }
    }

    private async Task AcceptLoopAsync(HttpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext context;
            try { context = await listener.GetContextAsync().ConfigureAwait(false); }
            catch (Exception) { return; } // listener stopped
            _ = Task.Run(() => HandleAsync(context, ct), ct);
        }
    }

    internal async Task HandleAsync(HttpListenerContext context, CancellationToken ct)
    {
        try
        {
            if (!string.Equals(context.Request.Headers["Host"], $"127.0.0.1:{_port}", StringComparison.OrdinalIgnoreCase))
            {
                Refuse(context, 421);
                return;
            }
            if (context.Request.HttpMethod != "GET" || !HasToken(context.Request.Url?.AbsolutePath))
            {
                Refuse(context, context.Request.HttpMethod != "GET" ? 405 : 404);
                return;
            }
            await _files.ServeRequestAsync(context, _contexts, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or OperationCanceledException
                                       or InvalidOperationException)
        {
            // The player went away mid-response (a seek abandons the previous request): not an error.
            try { context.Response.Abort(); } catch { /* already gone */ }
        }
    }

    private bool HasToken(string? absolutePath)
    {
        const string prefix = "/m/";
        if (absolutePath is null || !absolutePath.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var rest = absolutePath[prefix.Length..];
        var slash = rest.IndexOf('/');
        if (slash != _tokenText.Length || !rest[(slash)..].Equals("/session-file", StringComparison.Ordinal)) return false;
        return CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(rest[..slash]), Encoding.ASCII.GetBytes(_tokenText));
    }

    private static void Refuse(HttpListenerContext context, int status)
    {
        context.Response.StatusCode = status;
        context.Response.ContentLength64 = 0;
        context.Response.Close();
    }

    internal static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _cts.Cancel();
        try { _listener?.Close(); } catch { /* shutting down */ }
        _cts.Dispose();
    }
}
