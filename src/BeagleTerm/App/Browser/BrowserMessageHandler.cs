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
    private readonly LinkBrowserProfile? _profile;

    /// <param name="launch">Opens an address in the system browser; a test seam, <see cref="SystemBrowser.Open"/> by default.</param>
    /// <param name="profile">The browser profile the user chose for web pages; without it they go to <paramref name="launch"/>.</param>
    public BrowserMessageHandler(MessageSender sender, BrowserHub hub, Action<string>? launch = null, LinkBrowserProfile? profile = null)
    {
        _sender = sender;
        _hub = hub;
        _launch = launch ?? SystemBrowser.Open;
        _profile = profile;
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
        // Both read the browsers' own files, so off the read thread too.
        register("browser:openExternal", p => Task.Run(() => HandleOpenExternal(p)));
        register("browser:profiles", p => Task.Run(() => _sender.Reply("browser:profiles", RequestIds.From(p),
            new Dictionary<string, object?> { ["profiles"] = _profile?.Choices() ?? [] })));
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
    /// A <c>mailto:</c> or <c>tel:</c> address as it is handed to the operating system, or null when it is neither.
    /// The link can come from rendered content, so only what names a recipient and a draft is kept: of a mail address
    /// the fields of RFC 6068 a reader can see in the draft (some mail apps take others, such as a file to attach),
    /// and of a telephone number its digits and separators.
    /// </summary>
    internal static string? SystemAppUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || url.Length > MaxExternalUrlChars) return null;
        var colon = url.IndexOf(':');
        if (colon < 0) return null;
        var rest = url[(colon + 1)..].Split('#', 2)[0];
        switch (url[..colon].ToLowerInvariant())
        {
            case "tel":
                var number = Uri.UnescapeDataString(rest).Replace(" ", "");
                return TelephoneNumber.IsMatch(number) ? "tel:" + number : null;
            case "mailto":
                var parts = rest.Split('?', 2);
                var to = Escaped(parts[0]);
                var fields = (parts.Length > 1 ? parts[1] : "").Split('&')
                    .Select(f => f.Split('=', 2))
                    .Where(f => f.Length == 2 && DraftFields.Contains(f[0]))
                    .Where(f => !HasControl(f[1], inText: f[0].Equals("body", StringComparison.OrdinalIgnoreCase)))
                    .Select(f => $"{f[0].ToLowerInvariant()}={Escaped(f[1])}")
                    .ToList();
                if (HasControl(parts[0]) || (to.Length == 0 && fields.Count == 0)) return null;
                return "mailto:" + to + (fields.Count > 0 ? "?" + string.Join('&', fields) : "");
            default:
                return null;
        }
    }

    private static readonly System.Text.RegularExpressions.Regex TelephoneNumber = new(@"\A\+?[0-9*(][0-9*().\-]{0,63}(;ext=[0-9]{1,10})?\z");

    private static readonly HashSet<string> DraftFields = new(StringComparer.OrdinalIgnoreCase) { "to", "cc", "bcc", "subject", "body" };

    /// <summary>Line breaks and tabs belong in the text of a draft, and no other control character does. Elsewhere in an address none does: a mail app may start a header at a line break.</summary>
    private static bool HasControl(string value, bool inText = false) =>
        Uri.UnescapeDataString(value).Any(c => char.IsControl(c) && !(inText && c is '\r' or '\n' or '\t'));

    /// <summary>
    /// Decoded once and escaped again, so only URL-safe characters are left as they were written: those, the commas
    /// between addresses and the @ in one.
    /// </summary>
    private static string Escaped(string value) => string.Join(',', value.Split(',')
        .Select(part => Uri.EscapeDataString(Uri.UnescapeDataString(part)).Replace("%40", "@", StringComparison.Ordinal)));

    /// <summary>
    /// Opens an address in the user's own browser on this machine — where their logins and passkeys
    /// are, which is what a CLI's sign-in page needs. A browser panel is <c>browser:proxy</c>. A mail address or a
    /// telephone number goes the same way, to the app the system has for it.
    /// </summary>
    private void HandleOpenExternal(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var raw = payload.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
        var web = ExternalUrl(raw);
        if ((web ?? SystemAppUrl(raw)) is not { } url)
        {
            _sender.ReplyError("browser:openExternal", ids, "Only web, mail and telephone addresses can be opened");
            return;
        }

        try
        {
            if (web is null || _profile?.TryOpen(web) is not true) _launch(url);
            _sender.Reply("browser:openExternal", ids, new Dictionary<string, object?> { ["url"] = url });
        }
        catch (LinkBrowserProfile.GoneException)
        {
            _sender.ReplyError("browser:openExternal", ids,
                "The browser profile chosen for web pages is not on this computer any more. Choose another in Settings > General > Browser");
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[BrowserMessageHandler] openExternal failed: {ex.GetType().Name}: {ex.Message}");
            _sender.ReplyError("browser:openExternal", ids, "The address could not be opened on this computer");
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
            var windowOrigin = payload.TryGetProperty("windowOrigin", out var w) && w.ValueKind == JsonValueKind.String ? w.GetString() : null;
            var from = payload.TryGetProperty("from", out var f) && f.ValueKind == JsonValueKind.String ? f.GetString() : null;
            var (proxyUrl, targetUrl, origin) = _hub.Resolve(url, windowOrigin, from);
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
