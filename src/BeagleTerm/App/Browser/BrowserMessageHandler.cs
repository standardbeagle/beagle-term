using System.Text.Json;
using BeagleTerm.App.Handlers;

namespace BeagleTerm.App.Browser;

/// <summary>
/// Window-side messages for browser panels. <c>browser:proxy</c> asks for the loopback proxy URL of an
/// address; <c>browser:result</c> is the window's answer to a <c>browser:command</c> the hub sent, and
/// <c>window:callResult</c> its answer to a <c>window:call</c> (<see cref="WindowHub"/>).
/// </summary>
internal sealed class BrowserMessageHandler : IMessageHandler
{
    private readonly MessageSender _sender;
    private readonly BrowserHub _hub;
    private readonly Action<string> _launch;

    /// <param name="launch">Opens an address in the system browser; a test seam, <see cref="SystemBrowser.Open"/> by default.</param>
    public BrowserMessageHandler(MessageSender sender, BrowserHub hub, Action<string>? launch = null)
    {
        _sender = sender;
        _hub = hub;
        _launch = launch ?? SystemBrowser.Open;
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        // Off the transport's read thread: the first address on an origin starts its proxy (a listener
        // bind, which took 1.8s on a Windows window), and a handler's synchronous prefix holds every
        // later message — the page's browser:result answers included — until it returns.
        register("browser:proxy", p => Task.Run(() => HandleProxy(p)));
        register("browser:result", p => { _hub.Complete(p); return Task.CompletedTask; });
        // The page's answer to a window.call (WindowHub.CallAsync); same round trip, its own message pair.
        register("window:callResult", p => { _hub.Windows.Complete(p); return Task.CompletedTask; });
        register("browser:openExternal", p => { HandleOpenExternal(p); return Task.CompletedTask; });
        // What a watched panel's page collected (console, errors, network, navigations), for the daemons watching it.
        register("browser:telemetry", p => { _hub.Telemetry.OnTelemetry(p); return Task.CompletedTask; });
    }

    /// <summary>Longest address handed to the system browser (mirrors the daemon's process.openUrl cap).</summary>
    internal const int MaxExternalUrlChars = 8192;

    /// <summary>
    /// The address as it is handed to the operating system, or null when it must not be: only an
    /// absolute http or https address, re-serialized from its parse so nothing but a URL reaches the
    /// shell. The address can come from a program on a remote host (<c>process:urlRequested</c>), so
    /// the window checks it itself rather than trusting the daemon's check.
    /// </summary>
    internal static string? ExternalUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || url.Length > MaxExternalUrlChars) return null;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return null;
        return uri.AbsoluteUri;
    }

    /// <summary>
    /// Opens an address in the user's own browser on this machine — where their logins and passkeys
    /// are, which is what a CLI's sign-in page needs. A browser panel is <c>browser:proxy</c>.
    /// </summary>
    private void HandleOpenExternal(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var raw = payload.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
        if (ExternalUrl(raw) is not { } url)
        {
            _sender.ReplyError("browser:openExternal", ids, "Only http and https addresses can be opened in the browser");
            return;
        }

        try
        {
            _launch(url);
            _sender.Reply("browser:openExternal", ids, new Dictionary<string, object?> { ["url"] = url });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[BrowserMessageHandler] openExternal failed: {ex.GetType().Name}: {ex.Message}");
            _sender.ReplyError("browser:openExternal", ids, "The browser could not be opened");
        }
    }

    private void HandleProxy(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var url = payload.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
        if (string.IsNullOrWhiteSpace(url))
        {
            _sender.ReplyError("browser:proxy", ids, "browser:proxy requires 'url'");
            return;
        }

        try
        {
            var (proxyUrl, targetUrl, origin) = _hub.Resolve(url);
            _sender.Reply("browser:proxy", ids, new Dictionary<string, object?>
            {
                ["proxyUrl"] = proxyUrl,
                ["targetUrl"] = targetUrl,
                ["origin"] = origin,
            });
        }
        catch (BeagleTerm.Terminal.ControlCommandException)
        {
            // The hub refuses only what a panel cannot show (not http/https) or a shutdown in progress.
            _sender.ReplyError("browser:proxy", ids, "Only http and https addresses can be shown in a browser panel");
        }
        catch (Exception)
        {
            _sender.ReplyError("browser:proxy", ids, "The address could not be opened in a browser panel");
        }
    }
}
