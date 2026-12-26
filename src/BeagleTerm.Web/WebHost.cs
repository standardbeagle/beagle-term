using System.Net;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.App.RemoteAccess;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Utilities;
using BeagleTerm.Web.Auth;
using BeagleTerm.Web.Push;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BeagleTerm.Web;

/// <summary>What <c>beagle-web</c> was asked for.</summary>
/// <param name="PagesHost">The address of dev servers' pages, <c>name:port</c> as the browser sends it (<see cref="WebPageRelay"/>); null for none.</param>
/// <param name="MorePagesHosts">Further addresses, so that several pages can be open.</param>
/// <param name="PagesHostIsShared">Whether a phone reaches one of those now; null when all are.</param>
internal sealed record WebHostOptions(int Port, IReadOnlyList<string> AllowedHosts, string Wwwroot, string? PagesHost = null, int PagesPort = WebHostOptions.DefaultPagesPort,
    IReadOnlyList<string>? MorePagesHosts = null, Func<string, bool>? PagesHostIsShared = null)
{
    public const int DefaultPort = 5290;
    public const int DefaultPagesPort = PhonePagesSwitch.DefaultPort;
}

/// <summary>
/// <c>beagle-web</c> (<c>BeagleTerm --serve</c> and <c>bctl web start</c> launch it): the headless web host
/// that relays the user's paired phone or browser (docs/design/web-client/DESIGN.md, W3-contract.md). It is a
/// second GUI backend on the instance, and nothing it does may take what belongs to the desktop window.
///
/// <para>
/// <b>An add-on, in its own executable.</b> BeagleTerm is a terminal first: this project alone carries the
/// <c>Microsoft.AspNetCore.App</c> framework, so the desktop app launches on a machine with only the .NET
/// runtime, and a package without <c>beagle-web</c> is still a complete BeagleTerm
/// (<c>WebAddonBoundaryTests</c>, <c>scripts/verify-package.ps1</c>).
/// </para>
/// <para>
/// <b>Kestrel, not HttpListener.</b> <c>tailscale serve</c> forwards the browser's
/// <c>Host: box.tailnet.ts.net:8443</c> to 127.0.0.1, and the managed HttpListener matches its prefixes on the
/// Host header. Kestrel binds the loopback address and leaves Host to <see cref="WebRequestPolicy"/>.
/// </para>
/// <para>
/// <b>Who gets in.</b> Static files are public (they hold no data). <c>/api/*</c> pairs a device and signs it in
/// (<see cref="WebApi"/>). <c>/ws</c> needs a device session cookie AND the exact Origin; each device's frames
/// pass its scopes (<see cref="DeviceGate"/>) and then the router's gate (<see cref="RouterOptions"/>, the
/// union), and nothing else reaches a handler.
/// </para>
/// </summary>
internal sealed class WebHost : IAsyncDisposable
{
    /// <summary>The router's gate: every type some device scope allows (<see cref="DeviceGate.RouterGate"/>).</summary>
    public static MessageGate Gate => DeviceGate.RouterGate;

    /// <summary>
    /// How the web host's router is built (no control socket, remote window, <see cref="Gate"/>, and the attach-only
    /// view of the user's remote hosts — which <see cref="RestrictRemoteConnects"/> makes safe before it is built).
    /// </summary>
    public static MessageRouterOptions RouterOptions { get; } = new()
    {
        ControlSocket = false,
        AppUpdates = false,
        // The window's process is the one that counts and sends usage statistics.
        Telemetry = false,
        RemoteWindow = true,
        RemoteHosts = true,
        Gate = Gate,
    };

    /// <summary>
    /// Makes every remote connect this PROCESS can make attach-only (<see cref="RemoteConnectPolicy.AttachOnly"/>),
    /// for good: the web host may look at a WSL or SSH host the computer already runs, and must never deploy to
    /// one, start or replace its daemon, take its deploy lock or prompt for its credentials. Called before the
    /// router exists, so there is no moment in which a full connect is possible.
    /// </summary>
    internal static void RestrictRemoteConnects()
    {
        WorkspaceConnectionManager.Default.RestrictToAttachOnly();
        WslConnectionManager.Default.RestrictToAttachOnly();
    }

    /// <summary>
    /// <see cref="RouterOptions"/> for this process: it starts the local daemon only where a daemon it starts is one the
    /// window can use (<see cref="LocalDaemonPlacement"/>: the user's desktop session, not elevated). Anywhere else —
    /// an ssh login's session 0, an elevated task — it attaches only and waits for the window's daemon; its pages say
    /// "BeagleTerm is not running on this computer yet". Attach-only everywhere was the alternative, and it would break
    /// the start-at-log-in entry (<c>bctl web start --at-login</c>), which runs before any window and in the right
    /// place, where starting the daemon is exactly what the window would have done.
    /// </summary>
    internal static MessageRouterOptions RouterOptionsHere()
    {
        var whyNot = LocalDaemonPlacement.WhyNotHere();
        if (whyNot is null) return RouterOptions;
        DiagnosticLog.Log($"[WebHost] attach-only: not starting a local session server, because {whyNot}; waiting for BeagleTerm's");
        return RouterOptions with { StartsLocalDaemon = false };
    }

    /// <summary>What every connection to home gets: the phone courier, and the registration.</summary>
    internal static void WireHome(HomeDaemon home, MessageRouter router, WebHostRegistration registration) =>
        home.Connected = (bridge, token) =>
        {
            router.CarryMessagesOn(bridge);
            return registration.OnConnectedAsync(bridge, token);
        };

    private readonly WebHostOptions _options;
    private readonly WebRequestPolicy _policy;
    private readonly WebAuth _auth;
    private readonly WebApi _api;
    private readonly MobileBuild _build;
    private WebApplication? _app;
    private ITimer? _sweep;
    private int _boundPort;

    public WebHost(WebHostOptions options, WebAuth auth, WebPushService? push = null)
    {
        _options = options;
        _auth = auth;
        Push = push;
        _policy = new WebRequestPolicy(() => _boundPort, options.AllowedHosts);
        _api = new WebApi(_policy, auth, push);
        _build = new MobileBuild(Path.GetFullPath(options.Wwwroot));
        // Every socket opens with the build this host serves: a deploy restarts the host, so the phone's reconnect
        // carries the news (MobileBuild).
        auth.Hub.Hello = _build.HelloFrame;
        // Every frame a device may be sent passes the notifier, connected device or not: the sleeping phone is the one to tell.
        if (push is not null) auth.Hub.Observer = push.Notifier.Observe;
    }

    /// <summary>Web Push (W6), or null when the push keys could not be opened (the host serves without push).</summary>
    public WebPushService? Push { get; }

    /// <summary>The port bound (the requested one, or the one the OS chose for port 0).</summary>
    public int Port => _boundPort;

    public WebAuth Auth => _auth;

    /// <summary>
    /// The builder's options. The content root is the install directory, never the working directory: the builder
    /// watches its content root for appsettings changes, recursively, and the working directory is whatever started
    /// the host — the home directory for the log-in entry, a checkout for <c>bctl web start</c>. Started from a
    /// home directory on Linux it took 44,000 of the user's 65,536 inotify watches (every directory under the tree),
    /// which starves every other watcher the user runs and fails the host's start once the limit is reached.
    /// Config reload is off as well: the host reads no configuration files.
    /// </summary>
    internal static WebApplicationOptions BuilderOptions() => new()
    {
        Args = ["--hostBuilder:reloadConfigOnChange=false"],
        ContentRootPath = AppContext.BaseDirectory,
    };

    public async Task StartAsync(CancellationToken ct = default)
    {
        var builder = WebApplication.CreateSlimBuilder(BuilderOptions());
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            // Loopback only, and this explicit endpoint overrides ASPNETCORE_URLS / URLS from the environment.
            kestrel.Listen(IPAddress.Loopback, _options.Port);
            kestrel.Limits.MaxRequestBodySize = 64 * 1024;
            // So that too many cookies reach CookieJar and not Kestrel's own refusal, which no phone gets out of.
            kestrel.Limits.MaxRequestHeadersTotalSize = CookieJar.MaxHeaderBytes;
            // A page on another port sets cookies this host is sent. Any byte in one is read, or Kestrel answers 400 for good.
            kestrel.RequestHeaderEncodingSelector = name => name.Equals("Cookie", StringComparison.OrdinalIgnoreCase) ? System.Text.Encoding.Latin1 : null;
            kestrel.ResponseHeaderEncodingSelector = name => name.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase) ? System.Text.Encoding.Latin1 : null;
            // Beyond what 20 devices need: 3 sockets each (DeviceSocketHub), and a few downloads and requests.
            kestrel.Limits.MaxConcurrentConnections = 256;
            kestrel.Limits.MaxConcurrentUpgradedConnections = 128;
        });
        var app = builder.Build();
        var wwwroot = Path.GetFullPath(_options.Wwwroot);
        app.UseWebSockets();
        app.Run(context => HandleAsync(context, wwwroot));
        await app.StartAsync(ct).ConfigureAwait(false);
        _app = app;

        var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses ?? [];
        _boundPort = addresses.Select(a => Uri.TryCreate(a, UriKind.Absolute, out var u) ? u.Port : 0).FirstOrDefault(p => p > 0);
        if (_boundPort == 0) _boundPort = _options.Port;
        _sweep = _auth.Time.CreateTimer(CallbackGuard.ForTimer("web session sweep", m => DiagnosticLog.Log(m), () => _auth.Sweep(), _auth.Time), null, WebAuth.SweepEvery, WebAuth.SweepEvery);
    }

    /// <summary>Where a page asks which build of the phone app this host serves (<see cref="MobileBuild"/>).</summary>
    internal const string VersionPath = "/m/version";

    /// <summary>The page each short path names.</summary>
    internal static string? PageFor(string path) => path switch
    {
        "/m" or "/m/" => "/mobile.html",
        "/pair" or "/pair/" => "/pair.html",
        _ => null,
    };

    /// <summary>One request: the Host and the caller first, then the API, the socket, or (only) a static file.</summary>
    private async Task HandleAsync(HttpContext context, string wwwroot)
    {
        var request = context.Request;
        var response = context.Response;
        foreach (var (name, value) in WebRequestPolicy.SecurityHeaders)
            response.Headers[name] = value;

        // Path is already unescaped by Kestrel (PathString); %2F stays encoded, so a slash cannot be smuggled.
        var path = request.Path.HasValue ? request.Path.Value! : "/";
        var host = request.Host.HasValue ? request.Host.Value : null;
        var origin = request.Headers.Origin.Count > 0 ? request.Headers.Origin.ToString() : null;
        var upgrade = request.Headers.ContainsKey("Upgrade")
            || HttpMethods.IsConnect(request.Method)
            || context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpUpgradeFeature>()?.IsUpgradableRequest == true;

        if (!_policy.HostAllowed(host))
        {
            await WriteAsync(context, ServedContent.Error(400, "Bad host"), upgrade).ConfigureAwait(false);
            return;
        }
        // Before the API, the socket and the files: no address answers a page of another origin.
        if (!WebRequestPolicy.CallerAllowed(request.Method, path, upgrade, request.Headers["Sec-Fetch-Site"],
            request.Headers["Sec-Fetch-Mode"], request.Headers["Sec-Fetch-Dest"]))
        {
            await WriteAsync(context, ServedContent.Error(403, "Bad origin"), upgrade).ConfigureAwait(false);
            return;
        }
        if (CookieJar.IsTooFull(request.Headers.Cookie))
        {
            await CookieJar.EmptyAsync(context).ConfigureAwait(false);
            return;
        }
        if (path.StartsWith("/api/", StringComparison.Ordinal) && !upgrade)
        {
            await _api.HandleAsync(context, path, origin).ConfigureAwait(false);
            return;
        }
        if (path == "/ws" && upgrade)
        {
            await AcceptSocketAsync(context, origin).ConfigureAwait(false);
            return;
        }
        if (path == "/" && !upgrade && request.Method is "GET" or "HEAD" && _policy.OriginAllowed(origin))
        {
            response.StatusCode = 302;
            response.Headers.Location = "/m/";
            return;
        }

        var decision = _policy.Decide(request.Method, path, host, origin, upgrade);
        if (decision.Serves && path == VersionPath)
        {
            // The build this host serves (MobileBuild), never cached: Cache-Control no-store is on every response.
            var body = System.Text.Encoding.UTF8.GetBytes(_build.VersionJson());
            await WriteAsync(context, new ServedContent(200, body, "application/json"), upgrade).ConfigureAwait(false);
            return;
        }
        var served = decision.Serves
            ? PackagedResourceServer.ResolveStaticFile(wwwroot, PageFor(path) ?? path)
            : ServedContent.Error(decision.Status, decision.Reason!);
        // Decided by the file found, not by how it was asked for: that page is served with its own headers or not at all.
        if (served.Status == 200 && WebRequestPolicy.IsFramePage(wwwroot, path) && path != WebRequestPolicy.FramePagePath)
            served = ServedContent.Error(404, "Not found");
        if (path == WebRequestPolicy.FramePagePath && served.Status == 200)
            foreach (var (name, value) in WebRequestPolicy.FramePageHeaders)
                response.Headers[name] = value;
        await WriteAsync(context, served, upgrade).ConfigureAwait(false);
    }

    private static async Task WriteAsync(HttpContext context, ServedContent served, bool upgrade)
    {
        var response = context.Response;
        if (upgrade) response.Headers.Connection = "close";
        response.StatusCode = served.Status;
        response.ContentType = served.HeaderContentType;
        response.ContentLength = served.Content.Length;
        if (!HttpMethods.IsHead(context.Request.Method))
            await response.Body.WriteAsync(served.Content, context.RequestAborted).ConfigureAwait(false);
    }

    /// <summary>
    /// <c>/ws</c>: the exact Origin (required here), no query string, a valid session cookie, and a free socket
    /// slot for the device — each refused as plain HTTP before the upgrade.
    /// </summary>
    private async Task AcceptSocketAsync(HttpContext context, string? origin)
    {
        if (origin is null || !_policy.OriginAllowed(origin))
        {
            await WriteAsync(context, ServedContent.Error(403, "Bad origin"), upgrade: true).ConfigureAwait(false);
            return;
        }
        if (context.Request.QueryString.HasValue || !context.WebSockets.IsWebSocketRequest)
        {
            await WriteAsync(context, ServedContent.Error(400, "Bad request"), upgrade: true).ConfigureAwait(false);
            return;
        }
        if (_auth.Sessions.Validate(_auth.Sessions.TokenIn(context.Request.Headers.Cookie)) is not { } session)
        {
            await WriteAsync(context, ServedContent.Error(401, "No session"), upgrade: true).ConfigureAwait(false);
            return;
        }
        if (!_auth.Hub.TryReserve(session.DeviceId))
        {
            await WriteAsync(context, ServedContent.Error(429, "Too many sockets"), upgrade: true).ConfigureAwait(false);
            return;
        }
        System.Net.WebSockets.WebSocket socket;
        try
        {
            socket = await context.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext
            {
                // A phone that vanished (sleep, lost network) is noticed and its slot freed.
                KeepAliveInterval = TimeSpan.FromSeconds(20),
                KeepAliveTimeout = TimeSpan.FromSeconds(40),
            }).ConfigureAwait(false);
        }
        catch
        {
            _auth.Hub.Release(session.DeviceId);
            throw;
        }
        await _auth.Hub.RunAsync(socket, session, context.RequestAborted).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        _sweep?.Dispose();
        // Before the server stops: it waits for the requests that are still answering.
        _auth.Downloads?.Dispose();
        _auth.Views?.Dispose();
        _auth.Hub.Dispose();
        if (_app is { } app)
        {
            _app = null;
            try { await app.StopAsync(CancellationToken.None).ConfigureAwait(false); }
            finally { await app.DisposeAsync().ConfigureAwait(false); }
        }
    }

    /// <summary>
    /// The pages as the user chose them in Settings, unless the command line names an address. A choice that is no address of its own
    /// costs the pages and nothing else.
    /// </summary>
    /// <param name="choicePath">Where the choice is, with the records of the other addresses beside it; null for the one address.</param>
    internal static WebHostOptions WithChosenPages(WebHostOptions options, PhonePagesChoice? choice, string? choicePath = null)
    {
        if (options.PagesHost is not null || choice is null or { Closed: true }) return options;
        try { WebPageRelay.CheckHost(choice.Host, options.AllowedHosts); }
        catch (ArgumentException)
        {
            DiagnosticLog.Log("[WebHost] the address chosen for dev servers' pages is not one of its own; none are served");
            return options;
        }
        options = options with { PagesHost = choice.Host, PagesPort = choice.Port };
        return choicePath is null ? options : options with
        {
            MorePagesHosts = [.. choice.MoreHosts().Where(h => !options.AllowedHosts.Any(a => a.Trim().Equals(h, StringComparison.OrdinalIgnoreCase)))],
            // Looked at for each page: Settings adds an address and takes one away while this host runs.
            PagesHostIsShared = host => choice.IsShared(choicePath, host),
        };
    }

    /// <summary>
    /// The address of dev servers' pages, where the options name one. A port that is taken costs the pages and nothing else: the app
    /// is served all the same, and answers that it has none.
    /// </summary>
    internal static async Task<WebPageRelay?> StartPagesAsync(WebHostOptions options, WebAuth auth, HostPorts ports, int appPort, CancellationToken ct, PagePlaces? places = null)
    {
        if (options.PagesHost is not { } name) return null;
        WebPageRelay? relay = null;
        relay = new WebPageRelay(new WebPages(auth, ports.Find,
            (host, port) => WebPages.IsDebugging(port) || (host is null && (port == appPort || port == relay!.Port)), places), options.PagesPort, [name, .. options.MorePagesHosts ?? []], isShared: options.PagesHostIsShared);
        try
        {
            await relay.StartAsync(ct).ConfigureAwait(false);
            DiagnosticLog.Log($"[WebHost] serving dev servers' pages on 127.0.0.1:{relay.Port}");
            return relay;
        }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or InvalidOperationException)
        {
            DiagnosticLog.Log($"[WebHost] could not bind 127.0.0.1:{options.PagesPort} for dev servers' pages: {ex.GetType().Name}");
            Console.Error.WriteLine($"Could not listen on 127.0.0.1:{options.PagesPort}: localhost pages do not open on a phone.");
            await relay.DisposeAsync().ConfigureAwait(false);
            return null;
        }
    }

    /// <summary>
    /// The entry point: take the instance's lock, build the router (its transport is the device sockets), bind,
    /// open web.sock, publish <c>web.json</c>, serve until cancelled. Returns the process exit code: 0 stopped,
    /// 2 another web host holds the lock, 1 could not start.
    /// </summary>
    public static async Task<int> RunAsync(WebHostOptions options, CancellationToken ct, IReadOnlyList<string>? launchArgs = null)
    {
        var settings = PathSettings.Current;
        var instance = BeagleTermPaths.InstanceName;
        string controlPath;
        try { controlPath = WebControlClient.PathFor(settings); }
        catch (SocketPathTooLongException ex)
        {
            // A setting to change, and no crash: uncaught it aborts, with a core dump and nothing that names the setting.
            Console.Error.WriteLine("beagle-web: " + ex.Message);
            return 1;
        }
        using var hostLock = WebHostLock.TryAcquire(BeagleTermPaths.WebLockPathFor(instance, settings));
        if (hostLock is null)
        {
            Console.Error.WriteLine($"A web host is already running for instance '{instance}' (bctl web status).");
            return 2;
        }
        WebHostEnd.Lock = hostLock;
        var choicePath = PhonePagesChoice.PathFor(settings);
        var chosen = PhonePagesChoice.Read(choicePath);
        options = WithChosenPages(options, chosen, choicePath);

        RestrictRemoteConnects();
        using var sessionManager = new SessionManager();
        var hubTime = TimeProvider.System;
        WebAuth? auth = null;
        WebPushService? push = null;
        HomeDaemon? home = null;
        WebHostRegistration? registration = null;
        using var homeStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task? homeLoop = null, takeBack = null;
        MessageRouter? router = null;
        try
        {
            // The hub is the router's transport, so it exists first; the router then owns the store the auth reads.
            var hub = new DeviceSocketHub(hubTime);
            router = new MessageRouter(hub, sessionManager, attention: null, RouterOptionsHere());
            var services = router.Services;
            // This computer's session server: the local one, or on a server with no desktop the one the user's
            // window deployed here (HomeDaemon). New devices are approved there, and the web host registers there.
            home = new HomeDaemon(async token =>
            {
                await services.LocalBridgeManager.TryInitializeAsync(token).ConfigureAwait(false);
                return await services.LocalBridgeManager.GetOrCreateBridgeAsync(new LocalTransportConfig(), token).ConfigureAwait(false);
            });
            var approver = new DaemonDeviceApprover(home.GetAsync);
            auth = new WebAuth(services.SessionStore, approver, hubTime, hub);
            auth.Approvals.Relay = new DaemonConsentRelay(home.GetAsync);
            var phones = router;
            auth.CancelGiven = device => phones.CancelGivenByAsync(device, ct);
            try { push = WebPushService.ForThisInstance(services.SessionStore, hubTime); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
            {
                // Without its keys the host still serves the inbox; Settings shows no device as subscribed.
                DiagnosticLog.Log($"[WebHost] push not available: {ex.GetType().Name}");
            }
            auth.Push = push;
            using var downloads = new WebDownloads(auth, router.HostFiles.OpenAsync);
            using var views = new WebViews(auth, router.HostFiles.OpenAsync);
            await using var host = new WebHost(options, auth, push);
            try
            {
                await host.StartAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or InvalidOperationException)
            {
                DiagnosticLog.Log($"[WebHost] could not bind 127.0.0.1:{options.Port}: {ex.GetType().Name}");
                Console.Error.WriteLine($"Could not listen on 127.0.0.1:{options.Port}.");
                return 1;
            }

            await using var pages = await StartPagesAsync(options, auth, router.HostPorts, host.Port, ct,
                new PagePlaces(Path.Combine(Path.GetDirectoryName(choicePath)!, PagePlaces.FileName))).ConfigureAwait(false);
            // Nobody waits for it: tailscale may answer much later, and the app is served meanwhile.
            // A choice that could not be read is read again there.
            if (PhonePagesSwitch.MustTakeBack(choicePath, pages?.Port))
                takeBack = PhonePagesSwitch.TakeBackAsync(new TailscaleCli(), choicePath, hubTime, homeStop.Token, pages?.Port);

            await using var control = new WebControlSocket(controlPath, auth.HandleControlAsync);
            try { control.Start(); }
            catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or UnauthorizedAccessException)
            {
                // Without web.sock Settings cannot make a pairing code; revocation still lands through the
                // table and the sweep. Serve anyway, and say so.
                DiagnosticLog.Log($"[WebHost] web.sock not started: {ex.GetType().Name}");
            }
            // Registered with home, the window that home serves can ask this host for a pairing code — the way a
            // window on another computer pairs a phone with it (webhost.*).
            registration = new WebHostRegistration(auth.HandleWindowCallAsync, () => WebHostRegistration.OriginFor(options.AllowedHosts, host.Port));
            WireHome(home, router, registration);
            homeLoop = home.RunAsync(homeStop.Token);

            hostLock.PublishInfo(BeagleTermPaths.WebInfoPathFor(instance, settings), host.Port, launchArgs,
                pages is null ? null : (options.PagesHost!, pages.Port), severalPages: options.PagesHostIsShared is not null);
            DiagnosticLog.Log($"[WebHost] serving on 127.0.0.1:{host.Port} for {options.AllowedHosts.Count} configured host name(s)");
            Console.WriteLine($"Serving http://127.0.0.1:{host.Port}/");

            try { await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            return 0;
        }
        finally
        {
            homeStop.Cancel();
            if (takeBack is not null)
            {
                try { await takeBack.ConfigureAwait(false); }
                catch (OperationCanceledException) { }
                catch (Exception ex) when (ex is not OutOfMemoryException) { DiagnosticLog.Log($"[WebHost] taking the share of the pages back: {ex.GetType().Name}"); }
            }
            if (homeLoop is not null) { try { await homeLoop.ConfigureAwait(false); } catch (Exception ex) when (ex is not OutOfMemoryException) { } }
            if (home is not null) await home.DisposeAsync().ConfigureAwait(false);
            registration?.Dispose();
            push?.Dispose();
            auth?.Dispose();
            if (router is not null) await router.DisposeAsync().ConfigureAwait(false);
        }
    }
}
