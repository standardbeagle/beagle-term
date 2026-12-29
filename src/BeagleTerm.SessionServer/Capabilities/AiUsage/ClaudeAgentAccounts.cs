using System.Text.Json;

namespace BeagleTerm.SessionServer.Capabilities.AiUsage;

/// <summary>
/// The Claude account a new agent starts on. <c>ai-usage pace --agent</c> decides it, caps included; the agent then keeps that account's
/// config folder for the whole conversation (<see cref="ClaudeConversationAccount"/>). The user's own sessions are not asked about here.
/// </summary>
internal sealed class ClaudeAgentAccounts(AiUsageCli cli, TimeProvider? time = null)
{
    private static readonly TimeSpan LookEvery = TimeSpan.FromMinutes(1), LookWaits = TimeSpan.FromSeconds(10);
    private const string Unread = "Which Claude account agents may use could not be read (ai-usage pace --agent)";
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private DateTimeOffset _lookedAt;
    private volatile string? _noneBecause;

    /// <summary>Why no agent of claude may start, as last read; null: one may, or nobody has asked yet.</summary>
    public string? NoneBecause => _noneBecause;

    /// <summary>
    /// The config folder to start in ("" is the default one), or why there is none now. Both null on a host that knows no accounts to
    /// choose from: its agents start as they are. An answer that can't be read is no account: the default one may be the one to spare.
    /// </summary>
    public async Task<(string? Folder, string? NoneBecause)> PickAsync(CancellationToken ct)
    {
        var answer = cli.Installed ? Read(await cli.AgentPaceAsync(ct).ConfigureAwait(false)) : (null, null);
        _noneBecause = answer.NoneBecause;
        return answer;
    }

    /// <summary>Keeps <see cref="NoneBecause"/> fresh. One that takes long goes on by itself, and what it said last stands.</summary>
    public async Task LookAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        if (now - _lookedAt < LookEvery) return;
        _lookedAt = now;
        try { await PickAsync(ct).WaitAsync(LookWaits, ct).ConfigureAwait(false); }
        catch (TimeoutException) { }
    }

    private static (string? Folder, string? NoneBecause) Read(HostToolOutput? said)
    {
        if (said is { ExitCode: AiUsageCli.UsageError }) return (null, null); // from before --agent: it knows of no caps either
        try
        {
            using var doc = JsonDocument.Parse(said?.Text ?? "");
            var o = doc.RootElement;
            if (o.TryGetProperty("launch", out var launch) && launch.GetString() is { } folder) return (folder, null);
            if (o.TryGetProperty("accounts", out var accounts) && accounts.GetArrayLength() == 0) return (null, null);
            if (o.TryGetProperty("why", out var why) && why.GetString() is { Length: > 0 } text) return (null, "No Claude account for agents: " + text);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { }
        return (null, Unread);
    }
}
