using BeagleTerm.App.Capabilities;
using BeagleTerm.App.Handlers;
using BeagleTerm.Capabilities;
using BeagleTerm.Pty.Transport;

namespace BeagleTerm.App.ClaudeAccounts;

/// <summary>A connected host, as the switcher needs it; tests fake it.</summary>
internal interface IClaudeAccountHost
{
    string Key { get; }
    string Label { get; }
    Task<ClaudeAccountStateResponse> StateAsync(bool fresh, CancellationToken ct);
    Task<ClaudeUsageResponse> UsageAsync(CancellationToken ct);
    Task<ClaudeLoginResponse> LoginAsync(string dir, string email, CancellationToken ct);
    /// <summary>A sign-in, as whoever the user is, in the folder the <c>/claude</c> chat of <paramref name="processId"/> runs on.</summary>
    Task<ClaudeLoginResponse> ChatLoginAsync(string processId, CancellationToken ct);
    Task<ClaudeLoginResult> LoginWaitAsync(string loginId, CancellationToken ct);
    Task LoginCancelAsync(string loginId, CancellationToken ct);
    Task ResumeAsync(IReadOnlyList<string> processIds, CancellationToken ct);
    Task AnnounceAsync((string Title, string Body, string Button)? notice, CancellationToken ct);
    /// <summary>Holds the host's port at the SAME number here, which the sign-in page returns to; null when it holds, else why not.</summary>
    string? HoldPort(int port, object holder);
    void ReleasePort(int port, object holder);
}

internal sealed class ClaudeAccountHost(string key, string label,
    Func<CancellationToken, Task<ISessionBridge>> bridge, Func<PortLeases?> ports) : IClaudeAccountHost
{
    public string Key => key;
    public string Label => label;

    private async Task<T> AskAsync<T>(Func<ClaudeAccountsProxy, Task<T>> ask, CancellationToken ct) =>
        await ask(new ClaudeAccountsProxy(await bridge(ct).ConfigureAwait(false))).ConfigureAwait(false);

    public Task<ClaudeAccountStateResponse> StateAsync(bool fresh, CancellationToken ct) => AskAsync(p => p.StateAsync(fresh, ct), ct);
    public Task<ClaudeUsageResponse> UsageAsync(CancellationToken ct) => AskAsync(p => p.UsageAsync(ct), ct);
    public Task<ClaudeLoginResponse> LoginAsync(string dir, string email, CancellationToken ct) => AskAsync(p => p.LoginAsync(dir, email, ct), ct);
    public Task<ClaudeLoginResponse> ChatLoginAsync(string processId, CancellationToken ct) => AskAsync(p => p.ChatLoginAsync(processId, ct), ct);
    public Task<ClaudeLoginResult> LoginWaitAsync(string loginId, CancellationToken ct) => AskAsync(p => p.LoginWaitAsync(loginId, ct), ct);
    public Task LoginCancelAsync(string loginId, CancellationToken ct) => AskAsync(p => p.LoginCancelAsync(loginId, ct), ct);
    public Task ResumeAsync(IReadOnlyList<string> processIds, CancellationToken ct) => AskAsync(p => p.ResumeAsync(processIds, ct), ct);
    public Task AnnounceAsync((string Title, string Body, string Button)? n, CancellationToken ct) => AskAsync(p => p.AnnounceAsync(n?.Title, n?.Body, n?.Button, ct), ct);

    public string? HoldPort(int port, object holder) => ports() is { } p ? p.Take(key, port, holder) : "The window is starting";
    public void ReleasePort(int port, object holder) => ports()?.Release(key, port, holder);

    /// <summary>This computer and every host with a live bridge. Never a reason to connect.</summary>
    public static IReadOnlyList<IClaudeAccountHost> Connected(Func<CancellationToken, Task<ISessionBridge>> local,
        SessionManagerBridgeResolver routes, Func<PortLeases?> ports)
    {
        var hosts = new List<IClaudeAccountHost> { new ClaudeAccountHost(TransportConfig.LocalConnectionKey, "this computer", local, ports) };
        var seen = new HashSet<string>(StringComparer.Ordinal) { TransportConfig.LocalConnectionKey };
        foreach (var id in routes.AllManagerIds())
        {
            var route = routes.RouteFor(id);
            if (!route.IsKnown || !route.HasBridgeManager || route.Config.ServedByLocalDaemon) continue;
            if (route.Config.ConnectionKey is not { } key || seen.Contains(key)) continue;
            var bridge = route.Manager.CanReportConnectedBridge ? route.Manager.TryGetConnectedBridge(route.Config) : null;
            if (bridge is null) continue;
            seen.Add(key);
            hosts.Add(new ClaudeAccountHost(key, route.Config.HostLabel, _ => Task.FromResult(bridge), ports));
        }
        return hosts;
    }

    /// <summary>The one of <paramref name="hosts"/> the session manager <paramref name="id"/> is on.</summary>
    public static IClaudeAccountHost? Of(IReadOnlyList<IClaudeAccountHost> hosts, SessionManagerBridgeResolver routes, string id)
    {
        var route = routes.RouteFor(id);
        if (!route.IsKnown) return null;
        var key = route.Config.ServedByLocalDaemon ? TransportConfig.LocalConnectionKey : route.Config.ConnectionKey;
        return hosts.FirstOrDefault(h => h.Key == key);
    }
}

/// <summary>The browsers of this computer; tests fake it.</summary>
internal interface IProfileBrowsers
{
    IReadOnlyList<ProfileBrowser> Installed();
    IReadOnlyList<BrowserProfile> Profiles(ProfileBrowser browser);
    string NewProfileDir(ProfileBrowser browser);
    void Open(ProfileBrowser browser, string profileDir, string url);
    /// <summary>In the browser the user opens links with.</summary>
    void OpenDefault(string url);
    /// <summary>How long since the user last touched the keyboard or mouse, in any program; null where that cannot be known.</summary>
    TimeSpan? Idle();
}

internal sealed class ProfileBrowsers : IProfileBrowsers
{
    public IReadOnlyList<ProfileBrowser> Installed() => ChromiumProfiles.Installed();
    public IReadOnlyList<BrowserProfile> Profiles(ProfileBrowser browser) => ChromiumProfiles.Profiles(browser);
    public string NewProfileDir(ProfileBrowser browser) => ChromiumProfiles.NewProfileDir(browser);
    public void Open(ProfileBrowser browser, string profileDir, string url) => ChromiumProfiles.Open(browser, profileDir, url);
    public void OpenDefault(string url) => ChromiumProfiles.OpenDefault(url);

    public TimeSpan? Idle()
    {
        if (!OperatingSystem.IsWindows()) return null;
        var last = new LastInputInfo { Size = (uint)System.Runtime.InteropServices.Marshal.SizeOf<LastInputInfo>() };
        return GetLastInputInfo(ref last) ? TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - last.Time)) : null;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct LastInputInfo { public uint Size; public uint Time; }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool GetLastInputInfo(ref LastInputInfo info);
}
