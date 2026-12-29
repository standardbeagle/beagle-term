namespace BeagleTerm.SessionServer.Capabilities.AiUsage;

/// <summary><c>ai-usage</c> on this host, which reads what every AI account has left. The one place that runs it.</summary>
/// <param name="run">Runs it with these arguments; tests fake it.</param>
internal sealed class AiUsageCli(Func<string, string?>? find = null, Func<string[], CancellationToken, Task<HostToolOutput?>>? run = null)
{
    private readonly Func<string, string?> _find = find ?? HostTool.Find;

    internal static readonly TimeSpan Budget = TimeSpan.FromSeconds(90);
    /// <summary>What ai-usage ends with when it does not know an argument.</summary>
    internal const int UsageError = 2;

    public bool Installed => _find("ai-usage") is not null;

    /// <summary><c>ai-usage pace --json</c>: the paced accounts and the one to use next; null when it is not here or did not answer.</summary>
    public async Task<string?> PaceAsync(CancellationToken ct) => (await RunAsync(ct, "pace", "--json").ConfigureAwait(false))?.Text;

    /// <summary><c>ai-usage pace --agent</c>: the account a new agent starts on here (<see cref="ClaudeAgentAccounts"/> reads it).</summary>
    public Task<HostToolOutput?> AgentPaceAsync(CancellationToken ct) => RunAsync(ct, "pace", "--agent", "--here", "--json");

    /// <summary>
    /// <c>ai-usage --json</c>: every account of every provider, with what was last read of those it cannot read now; null when
    /// it is not here or did not answer. It asks the providers unless it holds a reading younger than <paramref name="maxAge"/>;
    /// a version without <c>--max-age</c> always asks them.
    /// </summary>
    public async Task<string?> AccountsAsync(TimeSpan maxAge, CancellationToken ct)
    {
        var seconds = ((long)maxAge.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var said = await RunAsync(ct, "--json", "--max-age", seconds).ConfigureAwait(false);
        if (said is { ExitCode: UsageError }) said = await RunAsync(ct, "--json").ConfigureAwait(false);
        return said?.Text;
    }

    private Task<HostToolOutput?> RunAsync(CancellationToken ct, params string[] args) =>
        _find("ai-usage") is not { } tool ? Task.FromResult<HostToolOutput?>(null)
            : run is not null ? run(args, ct) : HostTool.RunAsync(HostTool.StartInfo(tool, args), Budget, ct);
}
