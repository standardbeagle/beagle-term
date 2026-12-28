using System.Text.Json;

namespace BeagleTerm.SessionServer.Addons;

/// <summary>
/// The daemon side of <see cref="IAddonHost"/>. An add-on is started the way the daemon re-runs a cut-off operation
/// (<see cref="Shutdown.OperationRelaunch"/>): as the daemon itself, through its own <c>sm.connect</c> and
/// <c>process.spawn</c>, so every rule a spawn gets applies (its terminal token, its operation record, the drain), and
/// then let go of, the way <c>bctl op start</c> lets go when it exits — released, never ended.
/// </summary>
internal sealed class DaemonAddonHost(
    ProcessRpcHandler processes,
    OperationStore operations,
    Func<Func<Func<string, object, Task<JsonElement>>, Task<string>>, Task<string>> withSelfClient,
    Func<bool> stopping,
    Func<string?> draining,
    Posts.HostNotices notices,
    Shutdown.ShutdownLedger? ledger,
    StatusItems.StatusItemStore statusItems,
    SupervisedKind kind) : IAddonHost
{
    /// <summary>The session manager the daemon's add-ons are spawned on.</summary>
    internal const string SessionKey = "beagleterm-addons";

    /// <summary>A start holds the supervisor's gate, so waiting for it is given up on; <see cref="AddonStarts"/> keeps it.</summary>
    private static readonly TimeSpan StartWait = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan StopWait = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan LostRecordPoll = TimeSpan.FromSeconds(15);

    private readonly AddonStarts _starts = new();

    public IServiceRunner? Runner => processes.ServiceRuns;
    public bool IsRun(string processId) => processes.IsTmanRun(processId);

    /// <summary>A part that waits for the user, else one in error, else the program as a whole, else its newest part.</summary>
    public ProgramStatusRecord? WordOf(string processId) =>
        processes.TryGetLiveProcess(processId, out var managed) ? WordOf(managed) : null;

    internal static ProgramStatusRecord? WordOf(ManagedProcess managed) =>
        managed.ProgramStatus is { Count: > 0 } records
            ? records.OrderBy(r => r.Record switch
                {
                    { State: ProgramStatusProtocol.Blocked } => 0,
                    { State: ProgramStatusProtocol.Error } => 1,
                    { Id: null } => 2,
                    _ => 3,
                }).ThenByDescending(r => r.Record.UpdatedAt).First().Record : null;

    public void ForgetWords(string processId, DateTimeOffset until)
    {
        if (processes.TryGetLiveProcess(processId, out var managed)) managed.ForgetSaidUntil(until.UtcDateTime);
    }

    public void KeepOutside(IReadOnlySet<string> tags) => processes.UntagOutsideServices(t => !tags.Contains(t));

    public string MachineName => Posts.PostRpcHandler.HostName();
    public string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    public bool Stopping => stopping();

    public IReadOnlyList<AddonProcess> Tagged(string tag) =>
        processes.LiveProcesses()
            .Where(p => processes.TagsOf(p.Id).Contains(tag, StringComparer.Ordinal))
            .Select(p => new AddonProcess(p.Id, p.Model.StartedAt))
            .OrderBy(p => p.StartedAt).ThenBy(p => p.ProcessId, StringComparer.Ordinal)
            .ToList();

    public IReadOnlyList<(string ProcessId, string Tag)> AllTagged() =>
        processes.LiveProcesses()
            .SelectMany(p => processes.TagsOf(p.Id).Where(t => t.StartsWith(kind.TagPrefix, StringComparison.Ordinal)).Select(t => (p.Id, t)))
            .ToList();

    /// <summary>
    /// The PATH an add-on's command is looked for on. On Windows a process keeps the one it was started with, so the user's and
    /// the machine's are read as they are now too: a program installed since is found by "Check again", not after a restart.
    /// </summary>
    private static string? SearchPath()
    {
        var own = Environment.GetEnvironmentVariable("PATH");
        if (!OperatingSystem.IsWindows()) return own;
        try
        {
            return string.Join(';', own, Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User),
                Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine));
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or IOException or UnauthorizedAccessException) { return own; }
    }

    public string? Resolve(string command) =>
        AddonRules.Resolve(command, SearchPath(), File.Exists, OperatingSystem.IsWindows(), Home,
            Environment.GetEnvironmentVariable("PATHEXT"));

    public Task<string> SpawnAsync(string name, string program, string[] args, string? cwd, string tag, AddonBooking? booking,
        IReadOnlyList<string> secrets, CancellationToken ct, bool once = false,
        bool comesBack = false) =>
        _starts.RunAsync(tag, () => draining() is var plan && plan is not null && !comesBack
                ? throw new AddonStartDeferred("the session server is draining for a replace")
                : StartAsync(name, program, args, cwd, tag, booking, secrets, plan),
            pid => processes.TryGetLiveProcess(pid, out _), StartWait, ct, once);

    private Task<string> StartAsync(string name, string program, string[] args, string? cwd, string tag, AddonBooking? booking, IReadOnlyList<string> secrets, string? plan) =>
        // One daemon client for the connect and the spawn, let go of afterwards (released, not ended).
        withSelfClient(async call =>
        {
            // Said here: a terminal opened for a folder that is not there would run it somewhere else.
            if (cwd is not null && !Directory.Exists(cwd)) throw new InvalidOperationException("its folder is not on this host");
            var connected = await call("sm.connect", new { connectionKind = "local", sessionKey = SessionKey, drainOverride = plan }).ConfigureAwait(false);
            var sessionManagerId = connected.TryGetProperty("sessionManagerId", out var sm) ? sm.GetString() : null;
            if (string.IsNullOrEmpty(sessionManagerId)) throw new InvalidOperationException("no session manager");
            var request = new Dictionary<string, object?>
            {
                ["sessionManagerId"] = sessionManagerId,
                ["command"] = program,
                ["args"] = args,
                ["cwd"] = cwd ?? Home,
                ["tags"] = new[] { tag },
                ["cols"] = 120,
                ["rows"] = 40,
                // Not under a job-control parent: a stop nobody resumes would freeze it (as for bctl op start).
                ["jobControl"] = false,
            };
            if (plan is not null) request[DrainPolicy.OverrideParam] = plan;
            if (secrets.Count > 0) request["secrets"] = secrets;
            if (booking is not null)
            {
                // The daemon's one booking decision (LaunchBooking): an add-on launch is long-lived, booked as a tman
                // service at this floor under one stable run name, so a copy an earlier server left under tman is replaced.
                request["launch"] = "addon";
                request["service"] = new { name = kind.Node + "-" + AddonRules.Key(name), cores = booking.Cores, mem = booking.MemoryMb, restart = booking.Restart, recycle = booking.Recycle?.Wire() };
            }
            var spawned = await call("process.spawn", request).ConfigureAwait(false);
            var processId = spawned.TryGetProperty("processId", out var pid) ? pid.GetString() : null;
            if (string.IsNullOrEmpty(processId)) throw new InvalidOperationException("no process id");
            // The daemon's own word for its own terminal: process.rename is for windows and terminals, and refuses it.
            if (processes.TryGetLiveProcess(processId, out var managed)) managed.GivenName = kind.Name + " " + name;
            return processId;
        });

    public async Task<AddonExit> WaitForExitAsync(string processId, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var op = operations.Get(OperationStore.IdForProcess(processId));
            if (op is not null && op.State != OperationStore.States.Lost)
            {
                await operations.WaitAsync(op, Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
                if (op.State != OperationStore.States.Lost) return new AddonExit(op.ExitCode, op.Tail);
            }
            // No record (or one evicted while it runs): the process itself is the answer.
            if (!processes.TryGetLiveProcess(processId, out _)) return new AddonExit(null, null);
            await Task.Delay(LostRecordPoll, ct).ConfigureAwait(false);
        }
        ct.ThrowIfCancellationRequested();
        return new AddonExit(null, null);
    }

    public async Task<bool> StopAsync(string processId)
    {
        if (!processes.TryGetLiveProcess(processId, out var managed)) return true;
        operations.RequestCancel(OperationStore.IdForProcess(processId));
        var deadline = DateTime.UtcNow + StopWait;
        try { await managed.TerminateAsync().WaitAsync(StopWait).ConfigureAwait(false); }
        catch (TimeoutException) { return false; }
        while (processes.TryGetLiveProcess(processId, out _) && DateTime.UtcNow < deadline)
            await Task.Delay(100).ConfigureAwait(false);
        return !processes.TryGetLiveProcess(processId, out _);
    }

    /// <summary>Only the terminal's first program is the service. Under tman that is tman, which starts the program again itself.</summary>
    public ResumeCommand? ResumeOf(string processId) =>
        processes.TryGetLiveProcess(processId, out var managed) && managed.CurrentResumeOwner is { } owner && owner.Pid == managed.Model.Pid
            ? managed.CurrentResume : null;

    public async Task LeaveAsync(string processId, TimeSpan grace)
    {
        if (!processes.TryGetLiveProcess(processId, out var managed)) return;
        operations.RequestCancel(OperationStore.IdForProcess(processId));
        await managed.TerminateAsync(grace: grace).ConfigureAwait(false);
    }

    public void Notice(string name, string? title, string body, bool amend = false) => notices.Addon(name, title, body, prefix: NoticePrefix, amend: amend);

    public void LeakNotice(string name, string? title, string body) => notices.Addon(name, title, body, Posts.HostNotices.ServiceLeak, NoticePrefix);

    private string NoticePrefix => kind.HasRules ? Posts.HostNotices.ServiceKeyPrefix : Posts.HostNotices.AddonKeyPrefix;

    public IReadOnlyList<string> MissingSecrets(IReadOnlyList<string> names) =>
        Secrets.SecretLeaseCache.Process.Resolve(names).Missing;

    public void Mark(string name, string? text, string? title, string? tone) => statusItems.PutAddon(name, text, title, tone);

    public void AddedOutside(string name, string? commandLine) => notices.Addon(name,
        $"The {kind.Name} {name} was added or changed in {kind.FileName}",
        (commandLine is null ? "Something else starts it now, and this session server no longer does."
            : $"With this session server it now runs:\n\n{AddonRpcHandler.CommandBlock([commandLine])}") + $"\n\nIf you did not do this, turn it off or remove it {kind.Off}.",
        Posts.HostNotices.AddonAdded, NoticePrefix);

    public void ForgetCut(string processId)
    {
        try { ledger?.Take(processId); }
        catch (Exception ex) { ServerLog.Log($"{kind.Log}: the stop record of {processId} was not taken ({ex.GetType().Name})"); }
    }
}
