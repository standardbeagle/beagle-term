using System.Text.Json;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Addons;

/// <summary>One agent CLI on this host and whether it has BeagleTerm's tools (<c>bctl agents status --json</c>).</summary>
/// <param name="SetUp">Its own configuration registers BeagleTerm's MCP server.</param>
/// <param name="File">The configuration file that says so.</param>
internal sealed record AgentIntegration(string Agent, string Title, bool Installed, bool SetUp, string? File, string? Problem);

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
    private readonly SemaphoreSlim _gate = new(1, 1);
    /// <summary>One change at a time: two would each write back the file they read.</summary>
    private readonly SemaphoreSlim _changing = new(1, 1);
    private (DateTimeOffset At, IReadOnlyList<AgentIntegration> List)? _last;

    public async Task<IReadOnlyList<AgentIntegration>> ListAsync(CancellationToken ct)
    {
        if (bctl is null) return [];
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_last is { } last && _time.GetUtcNow() - last.At < Fresh) return last.List;
            IReadOnlyList<AgentIntegration> list = [];
            try
            {
                var (exit, text, _) = await _run(bctl, ["agents", "status", "--json"], ct).ConfigureAwait(false);
                if (exit == 0)
                    list = JsonSerializer.Deserialize<List<AgentIntegration>>(text, JsonSerializerOptions.Web)?.Where(a => a?.Agent is not null).ToList() ?? [];
                else ServerLog.Log($"addons: bctl agents status exited with {exit}");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ServerLog.Log($"addons: agent integrations not read ({ex.GetType().Name})");
            }
            _last = (_time.GetUtcNow(), list);
            return list;
        }
        finally { _gate.Release(); }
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
            await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            _last = null;
            _gate.Release();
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
