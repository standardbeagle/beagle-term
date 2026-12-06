using System.Net;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Utilities;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BeagleTerm.Web;

/// <summary>What <c>beagle-web</c> was asked for.</summary>
internal sealed record WebHostOptions(int Port, IReadOnlyList<string> AllowedHosts, string Wwwroot)
{
    public const int DefaultPort = 5290;
}

/// <summary>
/// <c>beagle-web</c> (<c>BeagleTerm --serve</c> and <c>beaglectl web start</c> launch it): the headless web host
/// that will relay the user's paired phone or browser (docs/design/web-client/DESIGN.md). It is a second GUI
/// backend on the instance, and nothing it does may take what belongs to the desktop window.
///
/// <para>
/// <b>An add-on, in its own executable.</b> BeagleTerm is a terminal first: this project alone carries the
/// <c>Microsoft.AspNetCore.App</c> framework, so the desktop app launches on a machine with only the .NET
/// runtime, and a package without <c>beagle-web</c> is still a complete BeagleTerm
/// (<c>WebAddonBoundaryTests</c>, <c>scripts/verify-package.ps1</c>).
/// </para>
///
/// <para>
/// <b>Kestrel, not HttpListener.</b> <c>tailscale serve</c> forwards the browser's
/// <c>Host: box.tailnet.ts.net:8443</c> to 127.0.0.1, and the managed HttpListener matches its prefixes on the
/// Host header: measured, it answered every such request 404 while serving <c>127.0.0.1</c>, and the only
/// prefix that would accept the name (<c>+</c>/<c>*</c>) binds every interface. Kestrel binds the loopback
/// address and leaves Host to us, so the allowlist is checked here (<see cref="WebRequestPolicy"/>).
/// </para>
/// <para>
/// <b>W2 serves the static frontend and nothing else.</b> Every WebSocket is refused (403): there is no device
/// authentication until pairing lands, so no router exists yet. When one does it is built with
/// <see cref="RouterOptions"/> — no control socket (binding or disposing one would take beaglectl's away from
/// the window), a REMOTE window to every daemon, and <see cref="Gate"/> in front of every message type.
/// </para>
/// </summary>
internal sealed class WebHost : IAsyncDisposable
{
    /// <summary>
    /// Every type is refused until the device scopes (observe / respond / approve / terminal) are wired: the
    /// list grows per scope, never by flipping to allow-all.
    /// </summary>
    public static MessageGate Gate { get; } = MessageGate.Allow([]);

    /// <summary>How the web host's router is built (no control socket, remote window, <see cref="Gate"/>).</summary>
    public static MessageRouterOptions RouterOptions { get; } = new()
    {
        ControlSocket = false,
        RemoteWindow = true,
        Gate = Gate,
    };

    private readonly WebHostOptions _options;
    private readonly WebRequestPolicy _policy;
    private WebApplication? _app;
    private int _boundPort;

    public WebHost(WebHostOptions options)
    {
        _options = options;
        _policy = new WebRequestPolicy(() => _boundPort, options.AllowedHosts);
    }

    /// <summary>The port bound (the requested one, or the one the OS chose for port 0).</summary>
    public int Port => _boundPort;

    public async Task StartAsync(CancellationToken ct = default)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            // Loopback only, and this explicit endpoint overrides ASPNETCORE_URLS / URLS from the environment.
            kestrel.Listen(IPAddress.Loopback, _options.Port);
            kestrel.Limits.MaxRequestBodySize = 64 * 1024;
            kestrel.Limits.MaxRequestHeadersTotalSize = 32 * 1024;
        });
        var app = builder.Build();
        var wwwroot = Path.GetFullPath(_options.Wwwroot);
        app.Run(context => HandleAsync(context, _policy, wwwroot));
        await app.StartAsync(ct).ConfigureAwait(false);
        _app = app;

        var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses ?? [];
        _boundPort = addresses.Select(a => Uri.TryCreate(a, UriKind.Absolute, out var u) ? u.Port : 0).FirstOrDefault(p => p > 0);
        if (_boundPort == 0) _boundPort = _options.Port;
    }

    /// <summary>One request: the policy first, then (only) a static file.</summary>
    internal static async Task HandleAsync(HttpContext context, WebRequestPolicy policy, string wwwroot)
    {
        var request = context.Request;
        var response = context.Response;
        foreach (var (name, value) in WebRequestPolicy.SecurityHeaders)
            response.Headers[name] = value;

        var upgrade = request.Headers.ContainsKey("Upgrade")
            || HttpMethods.IsConnect(request.Method)
            || context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpUpgradeFeature>()?.IsUpgradableRequest == true;
        // Path is already unescaped by Kestrel (PathString); %2F stays encoded, so a slash cannot be smuggled.
        var path = request.Path.HasValue ? request.Path.Value! : "/";
        var origin = request.Headers.Origin.Count > 0 ? request.Headers.Origin.ToString() : null;
        var decision = policy.Decide(request.Method, path, request.Host.HasValue ? request.Host.Value : null, origin, upgrade);

        var served = decision.Serves
            ? PackagedResourceServer.ResolveStaticFile(wwwroot, path)
            : ServedContent.Error(decision.Status, decision.Reason!);
        if (upgrade) response.Headers.Connection = "close";
        response.StatusCode = served.Status;
        response.ContentType = served.HeaderContentType;
        response.ContentLength = served.Content.Length;
        if (!HttpMethods.IsHead(request.Method))
            await response.Body.WriteAsync(served.Content, context.RequestAborted).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is { } app)
        {
            _app = null;
            try { await app.StopAsync(CancellationToken.None).ConfigureAwait(false); }
            finally { await app.DisposeAsync().ConfigureAwait(false); }
        }
    }

    /// <summary>
    /// The entry point: take the instance's lock, bind, publish <c>web.json</c>, serve until
    /// cancelled. Returns the process exit code: 0 stopped, 2 another web host holds the lock, 1 could not start.
    /// </summary>
    public static async Task<int> RunAsync(WebHostOptions options, CancellationToken ct)
    {
        var settings = PathSettings.Current;
        var instance = BeagleTermPaths.InstanceName;
        using var hostLock = WebHostLock.TryAcquire(BeagleTermPaths.WebLockPathFor(instance, settings));
        if (hostLock is null)
        {
            Console.Error.WriteLine($"A web host is already running for instance '{instance}' (beaglectl web status).");
            return 2;
        }

        await using var host = new WebHost(options);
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
        hostLock.PublishInfo(BeagleTermPaths.WebInfoPathFor(instance, settings), host.Port);
        DiagnosticLog.Log($"[WebHost] serving on 127.0.0.1:{host.Port} for {options.AllowedHosts.Count} configured host name(s)");
        Console.WriteLine($"Serving http://127.0.0.1:{host.Port}/");

        try { await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        return 0;
    }
}
