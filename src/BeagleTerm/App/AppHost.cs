using System.Runtime.InteropServices;
using Photino.NET;
using BeagleTerm.App.Handlers;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty.Transport;

namespace BeagleTerm.App;

public sealed class AppHost : IDisposable, IAsyncDisposable
{
    private readonly PhotinoWindow _window;
    private readonly PhotinoTransport _transport;
    private readonly MessageRouter _router;
    private readonly WindowAttention _attention;
    private readonly SessionManager _sessionManager;
    private bool _disposed;

    /// <param name="onFatal">Reports a failure the window cannot recover from (the crash dialog, then exit).</param>
    public AppHost(string? devUrl = null, string? openUri = null, Action<Exception>? onFatal = null)
    {
        // The constructing thread runs the window's message loop (Run -> WaitForClose).
        UiThread.Capture();
        _sessionManager = new SessionManager();

        // LogVerbosity first, through the property rather than SetLogVerbosity: every Set* call
        // logs at the default level, and SendWebMessage logs the whole message on the UI thread
        // (see PhotinoLogging).
        _window = new PhotinoWindow { LogVerbosity = PhotinoLogging.Verbosity }
            .SetTitle("Beagle Terminal")
            .SetSize(1200, 800)
            .SetDevToolsEnabled(true)
            .Center();
        // Only the window's own page reads the clipboard by script, on WebKitGTK too. Paste by key, menu and middle click is the web
        // view's own and does not need this, nor does a copy. scripts/window-clipboard.mjs checks them.
        if (OperatingSystem.IsLinux())
            _window.SetJavascriptClipboardAccessEnabled(false);
        // This instance's own web view folder (BeagleTermPaths.WebViewDataDirectoryFor): every copy used to share
        // Photino's default, and WebView2 refuses a shared folder opened with different options.
        var webViewFolder = BeagleTerm.Utilities.BeagleTermPaths.WebViewDataDirectory(BeagleTerm.Utilities.PathSettings.Current);
        try
        {
            Directory.CreateDirectory(webViewFolder);
            _window.SetTemporaryFilesPath(webViewFolder);
            DiagnosticLog.Log($"[AppHost] web view data folder: {webViewFolder}");
        }
        catch (Exception ex)
        {
            // Not fatal here: Photino's default folder still works for a lone copy. The watchdog below reports a web
            // view that then fails to start.
            DiagnosticLog.Log($"[AppHost] could not use web view data folder {webViewFolder}: {ex.Message}");
        }
        _ = Browser.WebViewLeftovers.ClearHttpCacheOnce(BeagleTerm.Utilities.BeagleTermPaths.WebViewHttpCaches(BeagleTerm.Utilities.PathSettings.Current),
            line => DiagnosticLog.Log(line));
        // SetSize does not turn off Photino's UseOsDefaultSize (true by default), and the native side
        // then ignores the size: GTK sizes the window to its content (about 200x200 px), so the page
        // fell back to its narrow layout with no terminal and never opened a session; macOS used
        // 800x600. Windows keeps the OS default size it has always had.
        if (!OperatingSystem.IsWindows())
            _window.SetUseOsDefaultSize(false);

        // The window icon is separate from the exe icon: <ApplicationIcon> covers Explorer,
        // the taskbar and Alt+Tab, but Photino draws its own title bar and needs the file.
        // Guarded because a missing icon must never be fatal — a dev tree that has not run
        // tools/icon/build-icons.mjs should still launch, just without the icon.
        try
        {
            var iconPath = Path.Combine(AppContext.BaseDirectory, "beagle-term.ico");
            if (File.Exists(iconPath))
                _window.SetIconFile(iconPath);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"Could not set window icon: {ex.Message}");
        }

        _transport = new PhotinoTransport(_window, ownOrigin: string.IsNullOrEmpty(devUrl));
        // A packaged page speaks within a second or two of the window opening. One that has said nothing for a minute
        // never will: its web view did not start, and the first send to it would be a native crash (WebViewStartGate).
        // Not for a dev URL, where a Vite server that is down shows its own error page.
        if (onFatal is not null && string.IsNullOrEmpty(devUrl))
        {
            _transport.StartGate.StartWatchdog(WebViewStartGate.DefaultSilence, TimeProvider.System, () =>
            {
                var ex = new WebViewDidNotStartException(webViewFolder, WebViewStartGate.DefaultSilence);
                DiagnosticLog.Log($"[AppHost] {ex.Message}");
                onFatal(ex);
            });
        }

        // OS-level attention signalling. Focus is tracked here because the host is the only
        // place that knows it: a permission prompt raised while the user is in another app has
        // to reach them outside the window, and one raised while they are already looking must
        // not toast at them.
        _attention = new WindowAttention(() => _hwnd, (title, body) => _window.SendNotification(title, body));
        _window.WindowFocusIn += (_, _) => _attention.NoteFocused();
        _window.WindowFocusOut += (_, _) => _attention.WindowFocused = false;

        // WebView2 does not mark the page hidden when this window is minimized (only the host can,
        // through a controller Photino does not expose), so the page would keep every animation,
        // clock and preview poll running for nobody. Tell it; page-visibility.svelte.ts pauses them.
        // Deduplicated: a plain resize also arrives as "restored".
        _window.RegisterMinimizedHandler((_, _) => ReportMinimized(true));
        _window.RegisterRestoredHandler((_, _) => ReportMinimized(false));
        _window.RegisterMaximizedHandler((_, _) => ReportMinimized(false));

        _router = new MessageRouter(_transport, _sessionManager, _attention, MessageRouterOptions.ForAppHost(OperatingSystem.IsWindows()));
        // `window screenshot`: this window only, from the cached HWND (never the blocking getter).
        // Elsewhere there is no capturer and the verb answers unsupported.
        if (OperatingSystem.IsWindows())
            _router.Windows.Capturer = new WindowsWindowCapturer(() => _hwnd);

        if (!string.IsNullOrEmpty(devUrl))
        {
            _window.Load(LaunchUrl.WithOpen(new Uri(devUrl), openUri));
        }
        else
        {
            var indexPath = Path.Combine(AppContext.BaseDirectory, "wwwroot", "index.html");
            if (File.Exists(indexPath))
            {
                // Served through a custom scheme rather than file:// so the page is same-origin
                // with /session-file and /plugins/... — see PackagedResourceServer.
                var resources = new PackagedResourceServer(
                    Path.GetDirectoryName(indexPath)!,
                    _router.ViewFileServer,
                    _router.SessionContextManager,
                    _router.PluginService,
                    PackagedResourceServer.OriginForPlatform,
                    _transport.PageKey.OriginHalf);
                _window.RegisterCustomSchemeHandler(resources.Scheme, (object sender, string scheme, string url, out string contentType) =>
                {
                    // Not ours (on Windows the handler sees every https request): no stream means
                    // Photino leaves the request to WebView2, which fetches it as usual.
                    if (!resources.Owns(url))
                    {
                        contentType = "";
                        return null!;
                    }

                    ServedContent served;
                    try
                    {
                        served = Task.Run(() => resources.ResolveAsync(url)).WaitAsync(TimeSpan.FromSeconds(60))
                            .GetAwaiter().GetResult();
                    }
                    catch (Exception ex)
                    {
                        DiagnosticLog.Log($"[AppHost] custom scheme request failed: {ex.Message}");
                        served = ServedContent.Error(500, "Internal error");
                    }
                    contentType = served.HeaderContentType;
                    return new MemoryStream(served.Content);
                });
                // A Uri, never the string: Photino's Load(string) treats anything that is not
                // http(s) as a FILE PATH, logged "File beagle://app/index.html could not be found",
                // never set a start URL, and WaitForClose then threw "Startup Parameters Are Not
                // Valid" — every packaged build since the scheme was introduced failed to open.
                _window.Load(LaunchUrl.WithOpen(resources.IndexUrl, openUri));
            }
            else
            {
                _window.LoadRawString(GetFallbackHtml());
            }
        }

        _window.WindowClosing += OnWindowClosing;
        // From here a crash is "stopped unexpectedly", not "could not start": the user has seen
        // the window, and the crash dialog says so (CrashExplainer).
        _window.RegisterWindowCreatedHandler((_, _) =>
        {
            Crash.CrashPhase.MarkRunning();
            CloseOnSignals();
            // ON the UI thread, so Photino's getter runs inline here. Read anywhere else it marshals
            // to the UI thread and blocks until that thread answers — which is how a busy UI thread
            // used to stall the inbound message pump behind an attention:request. An HWND does not
            // change for the window's lifetime, so read it once and hand out the copy.
            if (OperatingSystem.IsWindows())
            {
                try { _hwnd = _window.WindowHandle; }
                catch (Exception ex) { DiagnosticLog.Log($"[AppHost] could not read the window handle: {ex.Message}"); }
            }

            // Only now: before the native window exists Photino's Invoke has nothing to post to.
            _probe = new UiResponsivenessProbe(
                work => _window.Invoke(work),
                () => UiResponsivenessProbe.DescribeProcess(_transport.OutboundPending, _transport.OutboundPendingChars),
                line => DiagnosticLog.Log(line));
            _probe.Start();
        });

        // Reachable from outside the window: the in-app menu, the tray icon, the Jump List, and a
        // second `BeagleTerm.exe --exit` / `--close-all`. All four funnel into RequestCommand.
        _router.RegisterAppHandlers(RequestCommand, PickPathsAsync);
        if (OperatingSystem.IsWindows())
        {
            // Named events exist only on Windows: .NET throws PlatformNotSupportedException for a named
            // EventWaitHandle anywhere else, and that killed the app at startup on Linux and macOS. The
            // senders (tray, Jump List, `--exit` / `--close-all`) are Windows-only too; the in-app menu
            // reaches RequestCommand without it.
            _control = new AppControl.Listener(RequestCommand);
            _tray = new TrayIcon("BeagleTerm", ShowWindow, RequestCommand, ReportScreenLocked);
            _ = Task.Run(WindowsShell.PublishJumpList);
        }
    }

    /// <summary>The window's native picker. Photino runs the dialog on the UI thread and awaits the choice.</summary>
    /// <remarks>
    /// A caller that names its own title picks ONE thing (the secrets backup folder, a backup file); the
    /// untitled upload pickers take several.
    /// </remarks>
    private async Task<string[]> PickPathsAsync(bool folders, string? title)
    {
        var chosen = folders
            ? await _window.ShowOpenFolderAsync(title ?? "Choose folders to upload", null, multiSelect: title is null)
            : await _window.ShowOpenFileAsync(title ?? "Choose files to upload", null, multiSelect: title is null);
        return chosen ?? [];
    }

    private AppControl.Listener? _control;
    private TrayIcon? _tray;
    private UiResponsivenessProbe? _probe;

    /// <summary>True when the run ended by "Close all": the caller stops the local daemon AFTER dispose.</summary>
    public bool CloseAllRequested { get; private set; }

    /// <summary>
    /// Exit closes the window and leaves the sessions running (the tmux model). Close all also
    /// stops the local daemon — but only once the router is disposed, because its bridge manager
    /// reconnects (and respawns) a daemon that dies underneath it.
    /// </summary>
    private void RequestCommand(AppCommand command)
    {
        if (command == AppCommand.CloseAll) CloseAllRequested = true;
        DiagnosticLog.Log($"[AppHost] {command} requested");
        // Close marshals to the UI thread and waits for it. One caller is the in-app menu, which
        // arrives on the inbound message pump: waiting there would hold every message behind it
        // for as long as the UI thread is busy. Nothing needs to wait for the close to land.
        _ = Task.Run(() =>
        {
            try { _window.Close(); }
            catch (Exception ex) { DiagnosticLog.Log($"[AppHost] close failed: {ex.Message}"); }
        });
    }

    /// <summary>
    /// A stop from outside on Linux and macOS (a log-out, <c>kill</c>, Ctrl+C in the terminal it was started from) closes the
    /// window like Exit. Unhandled, it ended the process under a web process that was still working, which then crashed now and
    /// then. Only the first signal: a second one ends the process, so a window that does not close can still be stopped. From
    /// the window's creation on, because until then there is nothing to close.
    /// </summary>
    private void CloseOnSignals()
    {
        if (OperatingSystem.IsWindows()) return;
        var asked = 0;
        _signals = new[] { PosixSignal.SIGTERM, PosixSignal.SIGINT, PosixSignal.SIGHUP }
            .Select(signal => PosixSignalRegistration.Create(signal, ctx =>
            {
                if (Interlocked.Exchange(ref asked, 1) != 0) return;
                ctx.Cancel = true;
                DiagnosticLog.Log($"[AppHost] {signal}");
                RequestCommand(AppCommand.Exit);
            })).ToArray();
    }

    private PosixSignalRegistration[] _signals = [];

    private bool _minimized;

    /// <summary>Raised on the UI thread; <see cref="PhotinoTransport.Send"/> only enqueues.</summary>
    private void ReportMinimized(bool minimized)
    {
        if (_minimized == minimized) return;
        _minimized = minimized;
        _probe?.SetMinimized(minimized);
        _transport.Send(WindowStateMessage(minimized));
    }

    internal static string WindowStateMessage(bool minimized) => minimized
        ? """{"type":"window:state","payload":{"minimized":true}}"""
        : """{"type":"window:state","payload":{"minimized":false}}""";

    /// <summary>
    /// Raised on the tray's thread. A message of its own, naming only the lock: minimizing comes from another thread, and
    /// neither may overwrite what the other said.
    /// </summary>
    private void ReportScreenLocked(bool locked)
    {
        DiagnosticLog.Log($"[AppHost] screen {(locked ? "locked" : "unlocked")}");
        _transport.Send(ScreenLockMessage(locked));
    }

    internal static string ScreenLockMessage(bool locked) => locked
        ? """{"type":"window:state","payload":{"locked":true}}"""
        : """{"type":"window:state","payload":{"locked":false}}""";

    /// <summary>Set once, on the UI thread, when the window is created. Zero until then.</summary>
    private volatile nint _hwnd;

    /// <summary>
    /// The tray icon's "show". Called on the tray's own thread; the cached handle needs no
    /// marshal, and the ...Async show posts rather than waiting on a UI thread that may be busy.
    /// </summary>
    private void ShowWindow()
    {
        if (!OperatingSystem.IsWindows()) return;
        var handle = _hwnd;
        if (handle == 0) return;
        ShowWindowAsync(handle, 9 /* SW_RESTORE */);
        SetForegroundWindow(handle);
    }

    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(nint hwnd, int cmd);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);

    public void Run()
    {
        _window.WaitForClose();
    }

    /// <summary>
    /// Runs ON the UI thread, so it only stops sends to the closing page. Everything else — router,
    /// bridges, connection managers — is disposed after <see cref="Run"/> returns, by Program's
    /// cleanup thread under its 3s cap. Disposing here put that teardown on the render thread with
    /// no bound at all, and left the cap guarding an already-disposed host.
    /// </summary>
    private bool OnWindowClosing(object sender, EventArgs e)
    {
        // A clean exit leaves this line and Program's "Shutdown complete"; a killed GUI's log just
        // stops. That difference is how a deploy's close is told apart from a kill after the fact.
        DiagnosticLog.Log("[AppHost] window closing");
        _probe?.Dispose();
        _transport.Dispose();
        // Every way to close comes through here: the window's button, Exit, a stop signal. The transport is closed, so
        // nothing the page still says would arrive.
        if (OperatingSystem.IsLinux()) WebKitPageProcess.End();
        return false; // Allow close
    }

    private static string GetFallbackHtml()
    {
        return """
            <!DOCTYPE html>
            <html>
            <head>
                <meta charset="UTF-8">
                <title>Beagle Terminal</title>
                <style>
                    body {
                        background: #1e1e1e;
                        color: #d4d4d4;
                        font-family: 'Consolas', 'Monaco', monospace;
                        padding: 20px;
                    }
                </style>
            </head>
            <body>
                <h1>Beagle Terminal</h1>
                <p>Frontend not found. Run <code>pnpm build</code> in BeagleTerm.Frontend.</p>
            </body>
            </html>
            """;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        // First: the window is closing, so nothing sent from here on can reach the page, and a
        // send queued now would be handed to a UI thread that is about to go away.
        _probe?.Dispose();
        _transport.Dispose();
        _tray?.Dispose();
        _control?.Dispose();
        foreach (var signal in _signals) signal.Dispose();
        _router.Dispose();
        _sessionManager.Dispose();
        WorkspaceConnectionManager.Default.Dispose();
        WslConnectionManager.Default.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return _router.DisposeAsync();
    }
}
