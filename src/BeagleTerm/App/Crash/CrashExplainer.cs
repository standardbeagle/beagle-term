using System.Reflection;
using BeagleTerm.Store;

namespace BeagleTerm.App.Crash;

/// <summary>Whether the window had come up when the failure happened.</summary>
internal static class CrashPhase
{
    private static int _running;

    /// <summary>Set once the window exists; a failure after this "stopped", before it "could not start".</summary>
    public static void MarkRunning() => Interlocked.Exchange(ref _running, 1);

    public static bool IsRunning => Volatile.Read(ref _running) == 1;
}

/// <summary>
/// What the crash dialog tells the user: what happened, in their terms, and what to do about it.
/// </summary>
/// <param name="Headline">One line, the dialog's main instruction.</param>
/// <param name="Explanation">Plain-language cause. Never an exception message, which can carry
/// paths, connection strings and internals (security requirement 3) — except where a message was
/// written to be shown (<see cref="SessionStoreSchemaTooNewException"/>).</param>
/// <param name="Remedy">What the user can do, when there is something specific.</param>
/// <param name="HelpUrl">A page that fixes it (a runtime download), shown as a link.</param>
/// <param name="HelpLabel">The link's text.</param>
internal sealed record CrashExplanation(
    string Headline,
    string Explanation,
    string? Remedy = null,
    string? HelpUrl = null,
    string? HelpLabel = null);

/// <summary>
/// Turns an exception into a <see cref="CrashExplanation"/>. Pure, so every case is unit-tested;
/// the dialog only renders what this returns.
///
/// <para>
/// The reason this exists: a startup crash used to say "BeagleTerm could not start
/// (ArgumentException)." — true, and useless. That one was Photino refusing to open a window with
/// nothing to show, i.e. a broken install, and the user could have been told exactly that.
/// </para>
/// </summary>
internal static class CrashExplainer
{
    /// <summary>
    /// Always true of this app and worth saying in every crash: terminals and agent chats live in
    /// the session server, a separate process, so the GUI going down does not take them with it.
    /// </summary>
    internal const string SessionsAreSafe =
        "Your terminals and agent chats run in the BeagleTerm session server, not in this window, so "
        + "they are still running. Start BeagleTerm again to pick up where you left off.";

    internal const string WebView2Url = "https://developer.microsoft.com/microsoft-edge/webview2/";

    public static CrashExplanation Explain(Exception ex, bool running)
    {
        var cause = Unwrap(ex);

        if (cause is SessionStoreSchemaTooNewException tooNew)
        {
            return new CrashExplanation(
                "This BeagleTerm is older than your saved sessions",
                tooNew.Message,
                "Update BeagleTerm to the newest build, or start the newer build you used last.");
        }

        if (cause is StoreUnavailableException store)
        {
            if (store.InnerException is SessionStoreSchemaTooNewException newer) return Explain(newer, running);
            return new CrashExplanation("BeagleTerm can't open your saved connections and settings", store.Message,
                "Then start BeagleTerm again.");
        }

        // Before IsWebView2Missing: the runtime may be installed and still refuse to start this window's web view.
        if (cause is WebViewDidNotStartException)
        {
            return new CrashExplanation(
                "BeagleTerm's window could not start its web view",
                "The window opened, but Microsoft Edge WebView2 never loaded its page. This happens when another "
                + "program is holding BeagleTerm's web view folder with different settings, or when the WebView2 "
                + "Runtime is damaged.",
                "Close other copies of BeagleTerm and start it again. If it keeps happening, reinstall the "
                + "WebView2 Runtime (the Evergreen installer). The log names the folder BeagleTerm used.",
                WebView2Url,
                "Download the WebView2 Runtime");
        }

        if (IsWebView2Missing(cause))
        {
            return new CrashExplanation(
                "BeagleTerm needs the Microsoft Edge WebView2 Runtime",
                "BeagleTerm draws its window with WebView2, and the runtime could not be found or started on this PC.",
                "Install the WebView2 Runtime (the Evergreen installer), then start BeagleTerm again.",
                WebView2Url,
                "Download the WebView2 Runtime");
        }

        if (IsNothingToShow(cause))
        {
            return new CrashExplanation(
                "BeagleTerm's window had nothing to show",
                "The app's interface could not be loaded, so the window was never opened. This usually means "
                + "the installation is incomplete or damaged — the interface files are missing, or could not be read.",
                "Reinstall BeagleTerm.");
        }

        if (MissingComponent(cause) is { } component)
        {
            return new CrashExplanation(
                "Part of BeagleTerm is missing",
                $"A component BeagleTerm needs could not be loaded: {component}. The installation is incomplete, "
                + "or was built for a different version of Windows or .NET.",
                "Reinstall BeagleTerm.");
        }

        if (cause is OutOfMemoryException or InsufficientExecutionStackException)
        {
            return new CrashExplanation(
                running ? "BeagleTerm ran out of memory" : "BeagleTerm did not have enough memory to start",
                "Windows could not give BeagleTerm the memory it asked for.",
                "Close some other applications and start BeagleTerm again.");
        }

        if (cause is Utilities.SocketPathTooLongException tooLong)
        {
            return new CrashExplanation(
                "BeagleTerm could not create its session server's address",
                tooLong.Configured
                    ? $"The runtime folder you configured ({tooLong.Directory}) is too long for a local socket address, which is limited to about 100 characters."
                    : $"The folder BeagleTerm uses for its session server ({tooLong.Directory}) is too long for a local socket address, which is limited to about 100 characters. This happens when TEMP or your user profile is in an unusually deep location.",
                "Choose a short folder (for example C:\\bt) and either set the BEAGLE_RUNTIME_DIR environment variable to it, or add the line \"runtime = C:\\bt\" to %USERPROFILE%\\.config\\beagleterm\\paths.conf. Then start BeagleTerm again.");
        }

        if (cause is UnauthorizedAccessException)
        {
            return new CrashExplanation(
                running ? "BeagleTerm lost access to a file it needs" : "BeagleTerm could not open a file it needs",
                "Windows refused access to one of BeagleTerm's files — its settings, session database or logs.",
                "Check that your user can write to your AppData folder, and that no other program has locked it.");
        }

        return running
            ? new CrashExplanation(
                "BeagleTerm stopped unexpectedly",
                $"Something went wrong inside the app ({cause.GetType().Name}), and the window had to close.")
            : new CrashExplanation(
                "BeagleTerm couldn't start",
                $"Something went wrong while the app was starting ({cause.GetType().Name}).");
    }

    /// <summary>
    /// The exception that actually explains the failure: the wrappers the runtime and the task
    /// machinery put around it say nothing about the cause.
    /// </summary>
    internal static Exception Unwrap(Exception ex)
    {
        var current = ex;
        for (var depth = 0; depth < 10; depth++)
        {
            Exception? inner = current switch
            {
                AggregateException agg when agg.InnerExceptions.Count == 1 => agg.InnerExceptions[0],
                TargetInvocationException tie => tie.InnerException,
                TypeInitializationException tinit => tinit.InnerException,
                _ => null
            };
            if (inner is null) return current;
            current = inner;
        }
        return current;
    }

    /// <summary>
    /// Photino's refusal to open a window that has no page: it validates its startup parameters
    /// and throws when neither a start URL nor a start string was set — which is what a failed
    /// page load leaves behind.
    /// </summary>
    private static bool IsNothingToShow(Exception ex) =>
        ex is ArgumentException
        && (ex.Message.Contains("Startup Parameters Are Not Valid", StringComparison.OrdinalIgnoreCase)
            || ex.Message.Contains("StartUrl", StringComparison.Ordinal));

    private static bool IsWebView2Missing(Exception ex)
    {
        for (Exception? e = ex; e is not null; e = e.InnerException)
        {
            if (e.Message.Contains("WebView2", StringComparison.OrdinalIgnoreCase)) return true;
            // REGDB_E_CLASSNOTREG / file-not-found from the WebView2 environment factory.
            if (e is System.Runtime.InteropServices.COMException com
                && (com.HResult == unchecked((int)0x80040154) || com.HResult == unchecked((int)0x80070002)))
                return true;
        }
        return false;
    }

    /// <summary>The name of a native or managed component that failed to load, if that is the cause.</summary>
    private static string? MissingComponent(Exception ex) => ex switch
    {
        DllNotFoundException dll => ComponentName(dll.Message) ?? "a native library",
        FileNotFoundException fnf when fnf.FileName is { Length: > 0 } name => ShortName(name),
        FileLoadException fle when fle.FileName is { Length: > 0 } name => ShortName(name),
        BadImageFormatException bad when bad.FileName is { Length: > 0 } name => ShortName(name),
        BadImageFormatException => "a library built for a different processor",
        TypeLoadException => "a .NET type in one of its libraries",
        _ => null
    };

    /// <summary>
    /// The quoted library name in "Unable to load DLL 'X' or one of its dependencies" — a name, not
    /// a path, so it is safe to show.
    /// </summary>
    private static string? ComponentName(string message)
    {
        var start = message.IndexOf('\'');
        if (start < 0) return null;
        var end = message.IndexOf('\'', start + 1);
        return end > start + 1 ? ShortName(message[(start + 1)..end]) : null;
    }

    /// <summary>An assembly display name or a path reduced to its simple name: never a full path.</summary>
    private static string ShortName(string name)
    {
        var simple = name.Split(',')[0].Trim();
        // Either separator, on any host: Path.GetFileName on Unix keeps a Windows path whole, and
        // what this guards is a user's directory names reaching the crash screen.
        return simple[(simple.LastIndexOfAny(['/', '\\']) + 1)..];
    }
}
