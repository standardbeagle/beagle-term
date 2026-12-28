using System.Runtime.InteropServices;

namespace BeagleTerm.Networking;

/// <summary>What this user's Windows proxy settings hold (Settings, Group Policy or an install script put them there).</summary>
/// <param name="Manual">The address typed in: <c>host:port</c>, or <c>http=host:port;https=host:port</c>.</param>
/// <param name="ScriptUrl">The setup script the settings name.</param>
internal sealed record WindowsProxySettings(string? Manual, string? ScriptUrl);

internal enum ProxyVouch
{
    No,
    /// <summary>A setup script is set that anyone on the network could have written, so what it says proves nothing.</summary>
    ScriptNotSecure,
    Yes,
}

/// <summary>
/// Whether a proxy's address came from this computer's configuration. Only such a proxy is offered the signed-in user's
/// credentials (<see cref="SystemProxyHandler"/>).
/// <para>
/// The system's answer to "which proxy" is not enough to tell. Windows has "Automatically detect settings" on by default, and
/// then takes a proxy from whatever network it is on (WPAD). On a hotel network that is anyone's machine, and an NTLM sign-in to
/// it hands over something that can be cracked or relayed. So an address counts only when a proxy variable of the
/// environment, the typed-in address, or the setup script the settings name gives it. The script counts only when it is
/// fetched over https: an http one is written by whoever runs the network, which is the same hotel again. Its proxy is still
/// used, just not signed in to.
/// </para>
/// </summary>
internal sealed class ConfiguredProxy
{
    private static readonly string[] Variables =
        ["https_proxy", "HTTPS_PROXY", "http_proxy", "HTTP_PROXY", "all_proxy", "ALL_PROXY"];

    private readonly Func<string, string?> _environment;
    private readonly Func<WindowsProxySettings?> _windows;
    private readonly Func<string, Uri, string?> _runScript;

    public ConfiguredProxy() : this(Environment.GetEnvironmentVariable, WinHttp.ReadSettings, WinHttp.RunScript) { }

    /// <param name="runScript">(script URL, destination) to the proxy list that script gives, or null.</param>
    internal ConfiguredProxy(Func<string, string?> environment, Func<WindowsProxySettings?> windows, Func<string, Uri, string?> runScript)
    {
        _environment = environment;
        _windows = windows;
        _runScript = runScript;
    }

    /// <summary>Whether the configuration itself names <paramref name="proxy"/> for <paramref name="destination"/>. Any doubt is a no.</summary>
    public ProxyVouch Vouch(Uri proxy, Uri? destination)
    {
        var address = Address(proxy);
        if (Variables.Any(v => AddressesIn(_environment(v)).Contains(address))) return ProxyVouch.Yes;
        if (_windows() is not { } settings) return ProxyVouch.No;
        if (AddressesIn(settings.Manual).Contains(address)) return ProxyVouch.Yes;
        if (settings.ScriptUrl is not { } script || destination is null) return ProxyVouch.No;
        if (!Uri.TryCreate(script, UriKind.Absolute, out var from) || from.Scheme != Uri.UriSchemeHttps) return ProxyVouch.ScriptNotSecure;
        return AddressesIn(_runScript(script, destination)).Contains(address) ? ProxyVouch.Yes : ProxyVouch.No;
    }

    /// <summary>Host and port only: a proxy URL may carry a user name and password, and this is what people and logs see.</summary>
    public static string Address(Uri proxy) => $"{proxy.Host.ToLowerInvariant()}:{proxy.Port}";

    /// <summary>
    /// The addresses in a proxy variable, a Windows proxy setting or a script's answer, as <see cref="Address"/> writes them:
    /// <c>http://user:pw@host:port/</c>, <c>host:port</c>, <c>http=host:port;https=host:port</c>.
    /// </summary>
    internal static IReadOnlyList<string> AddressesIn(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        var found = new List<string>();
        // A password may hold any of the separators, so a value with an '@' is one address, not a list.
        var entries = text.Contains('@') ? [text] : text.Split([' ', ';', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var raw in entries)
        {
            var entry = raw.Trim();
            var at = entry.LastIndexOf('@');
            var schemeEnd = entry.IndexOf("://", StringComparison.Ordinal);
            // "https=host:port": the part before '=' says which requests, and a scheme may still follow it.
            if (at < 0 && entry.IndexOf('=') is >= 0 and var eq && (schemeEnd < 0 || eq < schemeEnd))
            {
                entry = entry[(eq + 1)..];
                schemeEnd = entry.IndexOf("://", StringComparison.Ordinal);
            }
            var scheme = schemeEnd > 0 ? entry[..schemeEnd].ToLowerInvariant() : "http";
            var authority = at >= 0 ? entry[(at + 1)..] : schemeEnd > 0 ? entry[(schemeEnd + 3)..] : entry;
            if (Uri.TryCreate($"{(scheme == "https" ? "https" : "http")}://{authority}", UriKind.Absolute, out var uri) && uri.Host.Length > 0)
                found.Add(Address(uri));
        }
        return found;
    }

    /// <summary>The two questions .NET does not answer for us: what the user's settings are, and what their setup script alone says.</summary>
    private static class WinHttp
    {
        private const uint NoProxy = 1, UseConfigUrl = 2, NamedProxy = 3;

        public static WindowsProxySettings? ReadSettings()
        {
            if (!OperatingSystem.IsWindows() || !WinHttpGetIEProxyConfigForCurrentUser(out var c)) return null;
            try { return new WindowsProxySettings(Marshal.PtrToStringUni(c.Proxy), Marshal.PtrToStringUni(c.AutoConfigUrl)); }
            finally { Free(c.AutoConfigUrl); Free(c.Proxy); Free(c.ProxyBypass); }
        }

        /// <summary>Runs the named script only, never detection on the network. Windows caches the script.</summary>
        public static string? RunScript(string scriptUrl, Uri destination)
        {
            if (!OperatingSystem.IsWindows()) return null;
            var session = WinHttpOpen(null, NoProxy, null, null, 0);
            if (session == IntPtr.Zero) return null;
            try
            {
                WinHttpSetTimeouts(session, 5000, 5000, 5000, 5000);
                var options = new AutoProxyOptions { Flags = UseConfigUrl, AutoConfigUrl = scriptUrl };
                if (!WinHttpGetProxyForUrl(session, destination.GetLeftPart(UriPartial.Path), ref options, out var info)) return null;
                try { return info.AccessType == NamedProxy ? Marshal.PtrToStringUni(info.Proxy) : null; }
                finally { Free(info.Proxy); Free(info.ProxyBypass); }
            }
            finally { WinHttpCloseHandle(session); }
        }

        private static void Free(IntPtr p) { if (p != IntPtr.Zero) Marshal.FreeHGlobal(p); }

        [StructLayout(LayoutKind.Sequential)]
        private struct UserProxyConfig
        {
            [MarshalAs(UnmanagedType.Bool)] public bool AutoDetect;
            public IntPtr AutoConfigUrl, Proxy, ProxyBypass;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct AutoProxyOptions
        {
            public uint Flags, AutoDetectFlags;
            [MarshalAs(UnmanagedType.LPWStr)] public string? AutoConfigUrl;
            public IntPtr Reserved;
            public uint Reserved2;
            [MarshalAs(UnmanagedType.Bool)] public bool AutoLogonIfChallenged;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProxyInfo
        {
            public uint AccessType;
            public IntPtr Proxy, ProxyBypass;
        }

        [DllImport("winhttp.dll", SetLastError = true, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool WinHttpGetIEProxyConfigForCurrentUser(out UserProxyConfig config);

        [DllImport("winhttp.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern IntPtr WinHttpOpen(string? agent, uint accessType, string? proxy, string? bypass, uint flags);

        [DllImport("winhttp.dll", SetLastError = true, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool WinHttpSetTimeouts(IntPtr session, int resolve, int connect, int send, int receive);

        [DllImport("winhttp.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool WinHttpGetProxyForUrl(IntPtr session, string url, ref AutoProxyOptions options, out ProxyInfo info);

        [DllImport("winhttp.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool WinHttpCloseHandle(IntPtr handle);
    }
}
