using System.Management.Automation;
using System.Management.Automation.Runspaces;
using System.Reflection;

namespace BeagleTerm.PowerShell;

/// <summary>
/// Makes a native command run from a session runspace start with that session's environment.
/// </summary>
/// <remarks>
/// <para>
/// PowerShell starts a native command (<c>NativeCommandProcessor</c>) with a plain
/// <c>Process.Start</c> that inherits the process environment, and it finds one by searching the
/// process <c>PATH</c>. Neither knows about a session, and there is no hook at process creation.
/// What there is, is command lookup: <c>PostCommandLookupAction</c> sees the
/// <see cref="ApplicationInfo"/> every invocation resolved to, and may replace it.
/// </para>
/// <para>
/// So when the session's environment differs from the process's, the application is swapped for
/// one whose path is a single-use ticket (<see cref="SessionEnvironmentTickets"/>): on Windows the
/// session server's own executable in launcher mode, which starts the real target with the
/// session's environment, relays its exit code and stays out of the way; on Unix a self-deleting
/// script that <c>exec</c>s it. PowerShell still owns the invocation — argument binding, pipes,
/// <c>$?</c>, <c>$LASTEXITCODE</c>, stopping — because it is still a native command to PowerShell.
/// </para>
/// <para>
/// When the session changed <c>PATH</c> (or <c>PATHEXT</c>), a bare name is also re-resolved
/// against the session's search path, and a name PowerShell could not find at all is looked up
/// there by <c>CommandNotFoundAction</c>. Get-Command does not raise lookup actions, so PTY routing
/// (<c>CommandAliasResolver</c>) still sees the real application, and a name only the session's
/// <c>PATH</c> has is "not found" there, which already routes to a PTY — whose spawn resolves the
/// name with the session's environment.
/// </para>
/// <para>
/// A session whose environment matches the process's is untouched: no ticket, no extra process.
/// <c>BEAGLE_SESSION_ENV_LAUNCHER=off</c> disables the swap entirely (natives then inherit the
/// process environment, the behaviour before this type existed).
/// </para>
/// </remarks>
internal static class SessionEnvironmentCommandBinder
{
    internal const string DisableEnvVar = "BEAGLE_SESSION_ENV_LAUNCHER";

    // ApplicationInfo(string name, string path, ExecutionContext context) — internal. GetCommand and
    // `& path` both canonicalize a path, which would collapse the Windows ticket's "..".
    private static readonly ConstructorInfo? s_applicationCtor;
    private static readonly FieldInfo? s_lookupContext;

    // Same rule as NativeCommandProcessor.ShouldUseLegacyPassingStyle: these targets get
    // PowerShell's legacy argument quoting, which the launcher has to reproduce because the
    // ticket path it sees is an .exe.
    private static readonly HashSet<string> LegacyExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".js", ".wsf", ".cmd", ".bat", ".vbs" };
    private static readonly HashSet<string> LegacyCommands =
        new(StringComparer.OrdinalIgnoreCase) { "cmd", "cscript", "find", "sqlcmd", "wscript" };

    static SessionEnvironmentCommandBinder()
    {
        try
        {
            var contextType = typeof(PSObject).Assembly.GetType("System.Management.Automation.ExecutionContext");
            if (contextType is null) return;
            s_applicationCtor = typeof(ApplicationInfo).GetConstructor(
                BindingFlags.NonPublic | BindingFlags.Instance, null,
                [typeof(string), typeof(string), contextType], null);
            s_lookupContext = typeof(CommandLookupEventArgs).GetField("_context",
                BindingFlags.NonPublic | BindingFlags.Instance);
        }
        catch (Exception ex) when (ex is AmbiguousMatchException or TypeLoadException)
        {
            s_applicationCtor = null;
        }
    }

    internal static bool IsDisabled =>
        string.Equals(Environment.GetEnvironmentVariable(DisableEnvVar), "off", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether this SMA build exposes what the binder needs.</summary>
    internal static bool IsSupported => s_applicationCtor is not null && s_lookupContext is not null;

    /// <summary>
    /// Installs the lookup actions on <paramref name="runspace"/>, keeping any the runspace already
    /// had (a user's rc may set one) behind them.
    /// </summary>
    internal static void Install(Runspace runspace, SessionEnvironment environment)
    {
        if (!IsSupported)
        {
            PowerShellHost.StageLogger?.Invoke(
                "session environment: this PowerShell build hides ApplicationInfo's constructor; " +
                "native commands inherit the daemon's environment");
            return;
        }

        var invoke = runspace.SessionStateProxy.InvokeCommand;
        var previousPost = invoke.PostCommandLookupAction;
        var previousNotFound = invoke.CommandNotFoundAction;

        invoke.PostCommandLookupAction = (sender, e) =>
        {
            if (e.Command is ApplicationInfo application)
            {
                // PowerShell resolved the name against the DAEMON's PATH. When the pane's own PATH
                // does not hold it, that is not a different executable to rebind to: the command
                // does not exist in this pane, and it must fail lookup like any missing command.
                if (AbsentFromSessionPath(environment, e))
                    e.Command = null;
                else if (Rebind(environment, e, application) is { } rebound)
                    e.Command = rebound;
            }
            previousPost?.Invoke(sender, e);
        };

        invoke.CommandNotFoundAction = (sender, e) =>
        {
            if (e.Command is null && FindOnSessionPath(environment, e) is { } found)
            {
                e.Command = found;
                e.StopSearch = true;
                return;
            }
            previousNotFound?.Invoke(sender, e);
        };
    }

    private static CommandInfo? FindOnSessionPath(SessionEnvironment environment, CommandLookupEventArgs e)
    {
        if (!environment.OverridesSearchPath) return null;
        if (environment.ResolveExecutable(e.CommandName) is not { } path) return null;
        return BindTarget(environment, e, path) ?? NewApplication(e, Path.GetFileName(path), path);
    }

    /// <summary>
    /// True for a bare command name (no directory part — those mean exactly what they say) that
    /// the pane's overridden search path cannot find. A ticket path is the binder's own output.
    /// </summary>
    private static bool AbsentFromSessionPath(SessionEnvironment environment, CommandLookupEventArgs e)
    {
        var name = e.CommandName;
        if (!environment.OverridesSearchPath || IsDisabled) return false;
        if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(['/', '\\']) >= 0 || Path.IsPathRooted(name))
            return false;
        return environment.ResolveExecutable(name) is null;
    }

    private static CommandInfo? Rebind(SessionEnvironment environment, CommandLookupEventArgs e, ApplicationInfo application)
    {
        var target = application.Path;
        if (string.IsNullOrEmpty(target) || SessionEnvironmentTickets.IsTicketPath(target))
            return null;

        // A bare name resolved against the process PATH may name a different executable on the
        // session's. A name with a directory part means exactly what it says.
        var retargeted = false;
        if (environment.OverridesSearchPath && environment.ResolveExecutable(e.CommandName) is { } sessionPath
            && !string.Equals(sessionPath, target, OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            target = sessionPath;
            retargeted = true;
        }

        return BindTarget(environment, e, target)
            ?? (retargeted ? NewApplication(e, Path.GetFileName(target), target) : null);
    }

    /// <summary>
    /// The ticket application for <paramref name="target"/>, or null when none is needed (the
    /// session's environment is the process's) or none can be made (disabled, no launcher, an
    /// unwritable ticket directory) — the command then inherits the process environment.
    /// </summary>
    private static CommandInfo? BindTarget(SessionEnvironment environment, CommandLookupEventArgs e, string target)
    {
        if (!environment.DiffersFromProcess || IsDisabled) return null;

        var overlay = environment.SnapshotLaunchChanges();
        var set = new Dictionary<string, string>(SessionEnvironment.NameComparer);
        var unset = new List<string>();
        foreach (var (name, value) in overlay)
        {
            if (value is null) unset.Add(name);
            else set[name] = value;
        }

        try
        {
            if (OperatingSystem.IsWindows())
            {
                if (environment.NativeLauncherPath is not { } launcher || !File.Exists(launcher)) return null;
                var legacy = LegacyExtensions.Contains(Path.GetExtension(target))
                    || LegacyCommands.Contains(Path.GetFileNameWithoutExtension(target));
                var ticketPath = SessionEnvironmentTickets.WriteWindowsTicket(launcher,
                    new SessionEnvironmentTickets.Ticket(target, legacy, set, unset.ToArray()));
                return NewApplication(e, Path.GetFileName(target), ticketPath);
            }

            var script = SessionEnvironmentTickets.WriteUnixScript(
                new SessionEnvironmentTickets.Ticket(target, false, set, unset.ToArray()));
            return script is null ? null : NewApplication(e, Path.GetFileName(target), script);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            PowerShellHost.StageLogger?.Invoke(
                $"session environment: could not write a launch ticket ({ex.GetType().Name}); " +
                "the command inherits the daemon's environment");
            return null;
        }
    }

    private static ApplicationInfo? NewApplication(CommandLookupEventArgs e, string name, string path)
    {
        if (s_applicationCtor is null || s_lookupContext?.GetValue(e) is not { } context) return null;
        try
        {
            return (ApplicationInfo)s_applicationCtor.Invoke([name, path, context]);
        }
        catch (TargetInvocationException)
        {
            return null;
        }
    }
}
