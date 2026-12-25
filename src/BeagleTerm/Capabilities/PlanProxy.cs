using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Capabilities;

/// <summary>
/// GUI-side thin forwarder for what the planning pages ask a host: its projects, one project's work, its machines, its accounts
/// and its line of work. The daemon decides everything in an answer, so it is carried as it came: a field a newer daemon adds
/// reaches the page without a change here.
/// </summary>
internal sealed class PlanProxy(ISessionBridge bridge)
{
    public Task<(object? Result, string? Error, bool Unsupported)> OverviewAsync(bool refresh, CancellationToken ct) =>
        AskAsync(ProjectOverviewCapabilityMethods.Overview, new ProjectOverviewRequest(refresh ? true : null), ct);

    /// <summary>What waits for the user and what for an agent, on the whole host. It has nothing read anew.</summary>
    public Task<(object? Result, string? Error, bool Unsupported)> AttentionAsync(CancellationToken ct) =>
        AskAsync(ProjectWorkCapabilityMethods.Attention, null, ct);

    public Task<(object? Result, string? Error, bool Unsupported)> WorkAsync(string project, bool refresh, CancellationToken ct) =>
        AskAsync(ProjectWorkCapabilityMethods.Work, new ProjectWorkRequest(project, refresh ? true : null), ct);

    public Task<(object? Result, string? Error, bool Unsupported)> MachinesAsync(CancellationToken ct) =>
        AskAsync(MachineOutlookCapabilityMethods.Outlook, null, ct);

    public Task<(object? Result, string? Error, bool Unsupported)> AccountsAsync(CancellationToken ct) =>
        AskAsync(AccountOutlookCapabilityMethods.Outlook, null, ct);

    /// <summary>The line of work as it is planned; with <paramref name="move"/>, as it would be after that move. Changes nothing.</summary>
    public Task<(object? Result, string? Error, bool Unsupported)> BacklogAsync(IReadOnlyDictionary<string, object?>? move, CancellationToken ct) =>
        AskAsync("backlog.plan", move is null ? null : new { move }, ct);

    /// <summary>How well the host could take one more agent for a project (<see cref="BacklogFit"/>).</summary>
    public async Task<(BacklogFit? Result, string? Error, bool Unsupported)> FitAsync(string project, string? agent, CancellationToken ct)
    {
        var (result, error, unsupported) = await AskAsync("backlog.fit", agent is null ? new { project } : new { project, agent }, ct).ConfigureAwait(false);
        return ((result as JsonElement?)?.Deserialize<BacklogFit>(), error, unsupported);
    }

    private async Task<(object? Result, string? Error, bool Unsupported)> AskAsync(string method, object? args, CancellationToken ct)
    {
        var response = await bridge.SendRequestAsync(method, args, ct).ConfigureAwait(false);
        if (!response.IsError && response.Result is { ValueKind: JsonValueKind.Object } result) return (result.Clone(), null, false);
        if (response.Error?.Code == JsonRpcProtocol.MethodNotFound) return (null, "This host's session server is too old to show this", true);
        // A refusal with a reason is the daemon's own sentence for the user.
        return (null, response.Error is { Message: { Length: > 0 } said } refusal && RefusalReason.Of(refusal) is not null ? said : "The host could not read this", false);
    }
}
