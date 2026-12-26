using System.Diagnostics;
using BeagleTerm.Utilities;

namespace BeagleTerm.App;

/// <summary>
/// What an uninstall does beyond deleting the install folder (Velopack's <c>OnBeforeUninstallFastCallback</c>).
///
/// <para>
/// Velopack stops only the processes that run from the install folder. BeagleTerm's local session server does not:
/// it runs from a copy of its build under <see cref="BeagleTermPaths.ServerImageDirectory"/> (so an install can swap
/// the app while it runs), and its PTY host from another copy beside it. An uninstall
/// therefore left a daemon, its PTY host and ~100 MB of server images running and on disk.
/// </para>
/// <para>
/// So, in order: stop every BeagleTerm session server of this user, in EVERY instance, through the same graceful
/// stop <c>--stop-local --all-instances</c> and <see cref="AppControl.StopLocalDaemon"/> use
/// (<see cref="LocalServerDiscovery.StopAll"/>: <c>server.shutdown</c>, which saves state, then a kill after the
/// grace period); then end what still runs from BeagleTerm's program copies (the PTY hosts, which have no stop RPC and
/// keep a stopped daemon's terminals; a daemon discovery could not see); then remove every program copy. User
/// data — databases, transcripts, the secrets vault, settings, logs — is never touched, and the log says so.
/// </para>
/// <para>
/// Velopack kills the callback after 30 seconds, so each step runs against a share of <see cref="Budget"/> and the
/// cleanup moves on when one overruns, saying what it was still waiting for. A step that throws is logged and the
/// next one still runs.
/// </para>
/// </summary>
internal static class UninstallCleanup
{
    /// <summary>The whole cleanup's budget: under Velopack's 30s, with room for the callback's own exit.</summary>
    internal static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);

    /// <summary>What the stray-process and prune steps keep for themselves out of <see cref="Budget"/>.</summary>
    internal static readonly TimeSpan StrayShare = TimeSpan.FromSeconds(3);
    internal static readonly TimeSpan PruneShare = TimeSpan.FromSeconds(4);

    /// <summary>The steps, injectable so the order, the bounds and the logging are tested without real daemons.</summary>
    internal sealed record Steps(
        Func<Action<string>, IReadOnlyList<LocalServerDiscovery.Stopped>> StopDaemons,
        Func<Action<string>, IReadOnlyList<string>> StopStrays,
        Action<Action<string>> PruneCopies,
        IReadOnlyList<string> KeptUserData);

    internal sealed record Outcome(
        IReadOnlyList<LocalServerDiscovery.Stopped> Daemons,
        IReadOnlyList<string> Strays,
        bool DaemonsTimedOut,
        bool StraysTimedOut,
        bool PruneTimedOut);

    /// <summary>The real steps, for this user and every instance.</summary>
    internal static Steps ForThisUser()
    {
        var settings = PathSettings.Current;
        var dataRoot = BeagleTermPaths.DataDirectoryFor(null, settings);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var copyRoots = BeagleTermPaths.ProgramCopyRoots(settings, OperatingSystem.IsWindows(), localAppData);
        var kept = new List<string> { dataRoot };
        void Keep(string? path)
        {
            if (!string.IsNullOrEmpty(path) && !kept.Any(k => IsUnder(path, k))) kept.Add(path);
        }
        Keep(BeagleTermPaths.TranscriptDirectoryFor(null, settings));
        Keep(BeagleTermPaths.LogDirectoryFor(null, settings));
        Keep(BeagleTermPaths.FormerLogDirectoryFor(null, settings));
        Keep(BeagleTermPaths.StateDirectoryFor(null, settings));
        Keep(BeagleTermPaths.CrashDirectory(settings));
        Keep(BeagleTermPaths.WebViewDataDirectoryFor(null, settings, localAppData));

        return new Steps(
            StopDaemons: log => LocalServerDiscovery.StopAll(allInstances: true,
                reason: "BeagleTerm is being uninstalled", log: log, immediately: true),
            StopStrays: log => [.. copyRoots.SelectMany(root => StopProcessesRunningFrom(root, log))],
            PruneCopies: log => { foreach (var root in copyRoots) PruneCopies(root, log, keepRoot: root == dataRoot); },
            KeptUserData: kept);
    }

    /// <summary>Runs <paramref name="steps"/> within <paramref name="budget"/>. Never throws.</summary>
    internal static Outcome Run(Steps steps, Action<string> log, TimeSpan budget)
    {
        var clock = Stopwatch.StartNew();
        TimeSpan Left(TimeSpan reserve)
        {
            var left = budget - clock.Elapsed - reserve;
            return left > TimeSpan.Zero ? left : TimeSpan.Zero;
        }

        log("uninstall: stopping every BeagleTerm session server of this user, in every instance");
        var (daemons, daemonsTimedOut) = Bounded(() => steps.StopDaemons(log), Left(StrayShare + PruneShare), log, "stopping the session servers");
        daemons ??= [];
        foreach (var d in daemons)
            log($"uninstall: stopped the session server pid {d.Pid} ({d.Namespace}){(d.Graceful ? "" : ", killed after the grace period")}");
        if (daemons.Count == 0 && !daemonsTimedOut) log("uninstall: no session server was running");

        var (strays, straysTimedOut) = Bounded(() => steps.StopStrays(log), Left(PruneShare), log, "ending the PTY hosts");
        strays ??= [];
        foreach (var s in strays) log($"uninstall: ended {s}");

        var (_, pruneTimedOut) = Bounded<object?>(() => { steps.PruneCopies(log); return null; }, Left(TimeSpan.Zero), log,
            "removing the program copies");

        log("uninstall: user data is kept, never deleted by an uninstall (databases, transcripts, the secrets vault, "
            + "settings and logs, for every instance): " + string.Join("; ", steps.KeptUserData));
        return new Outcome(daemons, strays, daemonsTimedOut, straysTimedOut, pruneTimedOut);
    }

    /// <summary>Velopack's hook: the cleanup, logged to the diagnostic log and flushed before Velopack exits.</summary>
    internal static void OnBeforeUninstall()
    {
        try
        {
            Run(ForThisUser(), m => DiagnosticLog.Log($"[Uninstall] {m}"), Budget);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[Uninstall] cleanup failed: {ex}");
        }
        finally
        {
            try { DiagnosticLog.FlushNow(); } catch { /* the uninstall goes on regardless */ }
        }
    }

    private static (T? Result, bool TimedOut) Bounded<T>(Func<T> step, TimeSpan limit, Action<string> log, string what)
    {
        var task = Task.Run(step);
        try
        {
            if (task.Wait(limit)) return (task.Result, false);
            log($"uninstall: still {what} after {limit.TotalSeconds:0.#}s; going on without waiting (Velopack ends this at 30s)");
            return (default, true);
        }
        catch (AggregateException ex)
        {
            log($"uninstall: {what} failed: {ex.InnerException?.Message ?? ex.Message}");
            return (default, false);
        }
    }

    /// <summary>The executables a stray may run as: the PTY host, and a session server discovery did not find.</summary>
    internal static readonly string[] StrayProcessNames = ["BeagleTerm.PtyHost", "BeagleTerm.SessionServer"];

    /// <summary>
    /// Ends this user's BeagleTerm PTY hosts and session servers whose executable is under <paramref name="root"/>
    /// (server images, PTY host copies), with their trees. Another user's process cannot be read and is skipped.
    /// </summary>
    internal static IReadOnlyList<string> StopProcessesRunningFrom(string root, Action<string> log)
    {
        var ended = new List<string>();
        foreach (var name in StrayProcessNames)
        {
            foreach (var p in Process.GetProcessesByName(name))
            {
                using (p)
                {
                    string? path;
                    try { path = p.MainModule?.FileName; }
                    catch { continue; } // another user's, or exited
                    if (path is null || !IsUnder(path, root)) continue;
                    try
                    {
                        p.Kill(entireProcessTree: true);
                        p.WaitForExit(2000);
                        ended.Add($"{name} pid {p.Id} ({path})");
                    }
                    catch (Exception ex) { log($"uninstall: could not end {name} pid {p.Id}: {ex.Message}"); }
                }
            }
        }
        return ended;
    }

    /// <summary>
    /// Removes every copy of the program under <paramref name="root"/>, for every instance, and the folders that leaves empty.
    /// The root may be the user's data folder: only the folders copies are kept in are looked into, and only copies go.
    /// </summary>
    internal static void PruneCopies(string root, Action<string> log, bool keepRoot = false)
    {
        var instances = Path.Combine(root, "instances");
        string[] each = [root];
        Try(instances, () => { if (Directory.Exists(instances)) each = [root, .. Directory.GetDirectories(instances)]; });
        foreach (var folder in each.SelectMany(i => BeagleTermPaths.ProgramCopyFolderNames.Select(name => Path.Combine(i, name))))
        {
            Try(folder, () =>
            {
                if (!Directory.Exists(folder)) return;
                ServerImage.SweepCopies(folder, log);
                var left = Directory.EnumerateDirectories(folder).Count(d => Directory.EnumerateFiles(d, "BeagleTerm.*.dll").Any());
                log(left == 0
                    ? $"uninstall: no program copies left in {folder}"
                    : $"uninstall: {left} program cop{(left == 1 ? "y" : "ies")} left in {folder}: something still runs from it");
                RemoveIfEmpty(folder, log);
            });
        }
        foreach (var folder in each.Skip(1).Append(instances)) RemoveIfEmpty(folder, log);
        if (!keepRoot) RemoveIfEmpty(root, log); // the data folder can be one the user made

        // One folder that can't be read must not keep the others' copies here.
        void Try(string folder, Action step)
        {
            try { step(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { log($"uninstall: could not go through {folder}: {ex.Message}"); }
        }
    }

    private static void RemoveIfEmpty(string folder, Action<string> log)
    {
        try { if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { log($"uninstall: could not remove {folder}: {ex.Message}"); }
    }

    /// <summary>Whether <paramref name="path"/> is <paramref name="root"/> or inside it (case-insensitive, separator-blind).</summary>
    internal static bool IsUnder(string path, string root)
    {
        static string Norm(string p) => p.Replace('\\', '/').TrimEnd('/');
        var full = Norm(path);
        var r = Norm(root);
        if (r.Length == 0) return false;
        return string.Equals(full, r, StringComparison.OrdinalIgnoreCase)
            || full.StartsWith(r + "/", StringComparison.OrdinalIgnoreCase);
    }
}
