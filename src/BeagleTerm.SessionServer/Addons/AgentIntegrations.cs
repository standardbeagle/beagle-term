using System.Text.Json;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Addons;

/// <summary>One agent CLI on this host and whether it has BeagleTerm's tools (<c>bctl agents status --json</c>).</summary>
/// <param name="SetUp">Its own configuration registers BeagleTerm's MCP server.</param>
/// <param name="File">The configuration file that says so, or would.</param>
/// <param name="PerStart">A terminal gives it the tools at each start (<see cref="AgentPluginEnvironment"/>), with nothing in its configuration.</param>
/// <param name="Adds">What setting it up writes into <paramref name="File"/>.</param>
internal sealed record AgentIntegration(string Agent, string Title, bool Installed, bool SetUp, string? File, string? Problem,
    bool PerStart = false, string? Adds = null);

/// <summary>
/// The agent CLIs' own registrations, read and changed by <c>bctl agents</c> — the one owner of every agent's configuration
/// format. The daemon only runs it, at the user's word, and never writes an agent's file itself.
/// </summary>
internal sealed class AgentIntegrations(string? bctl, TimeProvider? time = null,
    Func<string, IReadOnlyList<string>, CancellationToken, Task<(int Exit, string Out, string Err)>>? run = null)
{
    private static readonly TimeSpan Fresh = TimeSpan.FromSeconds(15);
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Func<string, IReadOnlyList<string>, CancellationToken, Task<(int Exit, string Out, string Err)>> _run = run ?? RunAsync;
    private readonly object _lock = new();
    private int _changes;
    /// <summary>One change at a time: two would each write back the file they read.</summary>
    private readonly SemaphoreSlim _changing = new(1, 1);
    private (DateTimeOffset At, IReadOnlyList<AgentIntegration> List)? _last;

    private Task<IReadOnlyList<AgentIntegration>>? _reading;

    /// <summary>
    /// The agents as last read, for a page that must not wait on another program: at most <see cref="PageWait"/> for the first
    /// answer (<c>Ready</c> is false when it has not come), and the reading goes on behind it.
    /// </summary>
    public async Task<(IReadOnlyList<AgentIntegration> List, bool Ready)> ListForPageAsync(CancellationToken ct)
    {
        var reading = ListAsync(CancellationToken.None);
        if (reading.IsCompleted) return (await reading.ConfigureAwait(false), true);
        lock (_lock)
            if (_last is { } last) return (last.List, true);
        try { return (await reading.WaitAsync(PageWait, _time, ct).ConfigureAwait(false), true); }
        catch (TimeoutException) { return ([], false); }
    }

    /// <summary>How long a page waits for agents nobody has read yet.</summary>
    internal static readonly TimeSpan PageWait = TimeSpan.FromSeconds(2);

    /// <summary>The agents on this host, read now unless they were a moment ago. Askers at once share one reading.</summary>
    public Task<IReadOnlyList<AgentIntegration>> ListAsync(CancellationToken ct)
    {
        if (bctl is null) return Task.FromResult<IReadOnlyList<AgentIntegration>>([]);
        lock (_lock)
        {
            if (_last is { } last && _time.GetUtcNow() - last.At < Fresh) return Task.FromResult(last.List);
            if (_reading is not { IsCompleted: false }) _reading = ReadAsync(bctl);
            return _reading.WaitAsync(ct);
        }
    }

    private async Task<IReadOnlyList<AgentIntegration>> ReadAsync(string program)
    {
        var asked = Volatile.Read(ref _changes);
        IReadOnlyList<AgentIntegration> list = [];
        try
        {
            // Off the caller's thread from the start: starting the program is part of what may be slow.
            var (exit, text, _) = await Task.Run(() => _run(program, ["agents", "status", "--json"], CancellationToken.None)).ConfigureAwait(false);
            if (exit == 0)
                list = JsonSerializer.Deserialize<List<AgentIntegration>>(text, JsonSerializerOptions.Web)?.Where(a => a?.Agent is not null).ToList() ?? [];
            else ServerLog.Log($"addons: bctl agents status exited with {exit}");
        }
        catch (Exception ex) { ServerLog.Log($"addons: agent integrations not read ({ex.GetType().Name})"); }
        // One that began before a change would show what is no longer so.
        lock (_lock) if (asked == _changes) _last = (_time.GetUtcNow(), list);
        return list;
    }

    /// <summary>Registers BeagleTerm with <paramref name="agent"/>, or takes it out again. Null when done; else why not.</summary>
    public async Task<string?> SetAsync(string agent, bool on, CancellationToken ct)
    {
        if (bctl is null) return "This session server has no bctl beside it";
        if (!(await ListAsync(ct).ConfigureAwait(false)).Any(a => a.Agent == agent && a.Installed)) return "No such agent on this host";
        int exit;
        string err;
        await _changing.WaitAsync(ct).ConfigureAwait(false);
        try { (exit, _, err) = await _run(bctl, ["agents", on ? "setup" : "remove", "--agent", agent], ct).ConfigureAwait(false); }
        finally
        {
            // Read again whatever came of it, a cancelled change included.
            lock (_lock)
            {
                _changes++;
                _last = null;
                _reading = null;
            }
            _changing.Release();
        }
        if (exit == 0) return null;
        var line = StateSummary.ScreenRedactor.Redact(err).Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0);
        return line is null ? $"bctl agents exited with {exit}" : line.Length <= 300 ? line : line[..300];
    }

    private static async Task<(int, string, string)> RunAsync(string exe, IReadOnlyList<string> args, CancellationToken ct)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var r = await ProcessRunner.RunCappedAsync(exe, args.ToArray(), ct, new ProcessRunner.Options
        {
            WorkingDirectory = Directory.Exists(home) ? home : null,
            Timeout = TimeSpan.FromSeconds(60),
            MaxOutputBytes = 256 * 1024,
            NullStandardInput = true,
        }).ConfigureAwait(false);
        return (r.TimedOut ? -1 : r.ExitCode, r.Stdout, r.Stderr);
    }
}
