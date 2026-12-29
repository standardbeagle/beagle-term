using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Capabilities;

/// <summary>Thin GUI-side proxy for Git capability RPCs.</summary>
internal sealed class GitProxy
{
    /// <summary>
    /// The bridge's own deadline is on SILENCE and the daemon heartbeats a long request, so a
    /// <c>git fetch</c> to an unreachable remote never ends. This is a hard per-operation
    /// deadline on the GUI side, independent of the heartbeat. Operations that write commits one
    /// after another have none: the session server lets them finish (<c>GitServiceBase.TimeoutFor</c>),
    /// and "timed out" here would be said of a rebase that is still running. Nor has the removal of a worktree, which
    /// waits for its worker to end and deletes a folder of any size.
    /// </summary>
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan NetworkTimeout = TimeSpan.FromSeconds(120);
    private static readonly HashSet<string> NetworkMethods = new(StringComparer.Ordinal)
    {
        GitCapabilityMethods.Fetch, GitCapabilityMethods.Push, GitCapabilityMethods.Pull,
    };

    private static readonly HashSet<string> UnlimitedMethods = new(StringComparer.Ordinal)
    {
        GitCapabilityMethods.Rebase, GitCapabilityMethods.RebaseContinue,
        GitCapabilityMethods.RebaseSkip, GitCapabilityMethods.RebaseAbort,
        GitCapabilityMethods.CherryPick, GitCapabilityMethods.CherryPickContinue, GitCapabilityMethods.CherryPickAbort,
        GitCapabilityMethods.Merge, GitCapabilityMethods.MergeContinue, GitCapabilityMethods.MergeAbort,
        GitCapabilityMethods.HistoryApply, GitCapabilityMethods.HistoryGoBack,
        // The session server has its limit; giving up first would leave the user without the answer.
        GitCapabilityMethods.HistoryPush,
        GitCapabilityMethods.WorktreeRemove,
    };

    private readonly ISessionBridge _bridge;
    private readonly TimeSpan? _requestTimeout;

    public GitProxy(ISessionBridge bridge) : this(bridge, null) { }

    internal GitProxy(ISessionBridge bridge, TimeSpan? requestTimeout)
    {
        _bridge = bridge;
        _requestTimeout = requestTimeout;
    }

    /// <summary>The deadline for a request, or null for none.</summary>
    internal TimeSpan? TimeoutFor(string method, JsonElement payload = default)
    {
        if (UnlimitedMethods.Contains(method) || (method == GitCapabilityMethods.Pull && AsksForRebase(payload)))
            return null;
        return _requestTimeout ?? (NetworkMethods.Contains(method) ? NetworkTimeout : DefaultTimeout);
    }

    private static bool AsksForRebase(JsonElement payload)
        => payload.ValueKind == JsonValueKind.Object
           && payload.TryGetProperty("rebase", out var rebase) && rebase.ValueKind == JsonValueKind.True;

    /// <summary>The window that asks, named on the requests that only the user may make.</summary>
    public WindowDeclaration Window { get; init; } = WindowDeclaration.Local;

    public async Task<GitProxyResult> InvokeAsync(
        string method,
        JsonElement payload,
        string cwd,
        CancellationToken cancellationToken = default)
    {
        var parameters = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (payload.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in payload.EnumerateObject())
            {
                if (property.NameEquals("sessionId") || property.NameEquals("correlationId")
                    // Who asks is said below, never by the page.
                    || property.NameEquals("window") || property.NameEquals("callerToken"))
                    continue;
                parameters[property.Name] = property.Value.Clone();
            }
        }
        parameters["cwd"] = cwd;
        // On these, "remote" says where the window is; on push, pull and fetch it is git's remote.
        if (GitCapabilityMethods.IsTheUsers(method)) Window.Into(parameters);

        var timeout = TimeoutFor(method, payload);
        using var timeoutCts = new CancellationTokenSource(timeout ?? Timeout.InfiniteTimeSpan);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, timeoutCts.Token);

        JsonRpcResponse response;
        try
        {
            response = await _bridge.SendRequestAsync(method, parameters, linkedCts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
            when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return new GitProxyResult(null,
                $"Git request timed out after {timeout?.TotalSeconds:F0}s");
        }

        if (response.IsError)
            return new GitProxyResult(null, response.Error?.Message ?? "Git request failed");
        if (response.Result is not { ValueKind: JsonValueKind.Object } result)
            return new GitProxyResult(null, "Malformed Git response");
        return new GitProxyResult(result.Clone(), null);
    }
}

internal sealed record GitProxyResult(JsonElement? Payload, string? Error);
