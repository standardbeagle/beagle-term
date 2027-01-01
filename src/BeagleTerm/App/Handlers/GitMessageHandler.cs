using System.Text.Json;
using BeagleTerm.App.Capabilities;
using BeagleTerm.Capabilities;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Services.Diagnostics;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// Preserves the legacy frontend <c>git:*</c> message surface while forwarding every
/// operation to the active session bridge. Git execution and response shaping live on
/// the session server's Git capability handler.
/// </summary>
internal sealed class GitMessageHandler : IMessageHandler
{
    private static readonly IReadOnlyDictionary<string, string> Methods =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["git:stage"] = GitCapabilityMethods.Stage,
            ["git:unstage"] = GitCapabilityMethods.Unstage,
            ["git:stageHunk"] = GitCapabilityMethods.StageHunk,
            ["git:commit"] = GitCapabilityMethods.Commit,
            ["git:statusRefresh"] = GitCapabilityMethods.Status,
            ["git:diff"] = GitCapabilityMethods.Diff,
            ["git:blame"] = GitCapabilityMethods.Blame,
            ["git:dag"] = GitCapabilityMethods.Dag,
            ["git:stash:list"] = GitCapabilityMethods.StashList,
            ["git:stash:show"] = GitCapabilityMethods.StashShow,
            ["git:stash:push"] = GitCapabilityMethods.StashPush,
            ["git:stash:pop"] = GitCapabilityMethods.StashPop,
            ["git:stash:drop"] = GitCapabilityMethods.StashDrop,
            ["git:stash:apply"] = GitCapabilityMethods.StashApply,
            ["git:reflog"] = GitCapabilityMethods.Reflog,
            ["git:tag:list"] = GitCapabilityMethods.TagList,
            ["git:tag:create"] = GitCapabilityMethods.TagCreate,
            ["git:tag:delete"] = GitCapabilityMethods.TagDelete,
            ["git:commitDetail"] = GitCapabilityMethods.CommitDetail,
            ["git:bisect:start"] = GitCapabilityMethods.BisectStart,
            ["git:bisect:good"] = GitCapabilityMethods.BisectGood,
            ["git:bisect:bad"] = GitCapabilityMethods.BisectBad,
            ["git:bisect:skip"] = GitCapabilityMethods.BisectSkip,
            ["git:bisect:reset"] = GitCapabilityMethods.BisectReset,
            ["git:bisect:status"] = GitCapabilityMethods.BisectStatus,
            ["git:push"] = GitCapabilityMethods.Push,
            ["git:pull"] = GitCapabilityMethods.Pull,
            ["git:fetch"] = GitCapabilityMethods.Fetch,
            ["git:branches"] = GitCapabilityMethods.Branches,
            ["git:log"] = GitCapabilityMethods.Log,
            ["git:mergeState"] = GitCapabilityMethods.MergeState,
            ["git:historyPreview"] = GitCapabilityMethods.HistoryPreview,
            ["git:historyChanges"] = GitCapabilityMethods.HistoryChanges,
            ["git:historyEdit"] = GitCapabilityMethods.HistoryEdit,
            ["git:historySettle"] = GitCapabilityMethods.HistorySettle,
            ["git:historyGoTo"] = GitCapabilityMethods.HistoryGoTo,
            ["git:historyApply"] = GitCapabilityMethods.HistoryApply,
            ["git:historyGoBack"] = GitCapabilityMethods.HistoryGoBack,
            ["git:historyTest"] = GitCapabilityMethods.HistoryTest,
            ["git:historyTestStop"] = GitCapabilityMethods.HistoryTestStop,
            ["git:historyTestResults"] = GitCapabilityMethods.HistoryTestResults,
            ["git:historyPush"] = GitCapabilityMethods.HistoryPush,
            ["git:historyRestorePoints"] = GitCapabilityMethods.HistoryRestorePoints,
            ["git:historyForget"] = GitCapabilityMethods.HistoryForget,
            ["git:conflictFile"] = GitCapabilityMethods.ConflictFile,
            ["git:merge"] = GitCapabilityMethods.Merge,
            ["git:merge:abort"] = GitCapabilityMethods.MergeAbort,
            ["git:merge:continue"] = GitCapabilityMethods.MergeContinue,
            ["git:rebase"] = GitCapabilityMethods.Rebase,
            ["git:rebase:continue"] = GitCapabilityMethods.RebaseContinue,
            ["git:rebase:abort"] = GitCapabilityMethods.RebaseAbort,
            ["git:rebase:skip"] = GitCapabilityMethods.RebaseSkip,
            ["git:rebase:editTodo"] = GitCapabilityMethods.RebaseEditTodo,
            ["git:cherryPick"] = GitCapabilityMethods.CherryPick,
            ["git:cherryPick:abort"] = GitCapabilityMethods.CherryPickAbort,
            ["git:cherryPick:continue"] = GitCapabilityMethods.CherryPickContinue,
            ["git:resolveFile"] = GitCapabilityMethods.ResolveFile,
            ["git:checkoutConflict"] = GitCapabilityMethods.CheckoutConflict,
            ["git:diffSinceBase"] = GitCapabilityMethods.DiffSinceBase,
            ["git:changesSinceBase"] = GitCapabilityMethods.ChangesSinceBase,
            ["git:worktree:list"] = GitCapabilityMethods.WorktreeList,
            ["git:worktree:status"] = GitCapabilityMethods.WorktreeStatus,
            ["git:worktree:add"] = GitCapabilityMethods.WorktreeAdd,
            ["git:worktree:remove"] = GitCapabilityMethods.WorktreeRemove,
            ["git:branch:create"] = GitCapabilityMethods.BranchCreate,
            ["git:branch:delete"] = GitCapabilityMethods.BranchDelete
        };

    /// <summary>Which of the user's windows this is: the one on this computer, or one on another device.</summary>
    public WindowDeclaration Window { get; init; } = WindowDeclaration.Local;

    private readonly MessageSender _sender;
    private readonly Func<string?, Task<(ISessionBridge Bridge, string? Cwd)?>> _resolveSession;

    public GitMessageHandler(MessageSender sender, SessionContextManager sessionContextManager)
        : this(sender, async sessionId =>
        {
            if (SessionContextResolution.Resolve(sessionContextManager, sessionId) is not { } context)
                return null;
            // Cwd is nullable on purpose: a session that cannot report where it is must produce
            // a visible error, not a git invocation in some other directory. The payload may
            // still carry its own cwd, which is why this is not an early return.
            return (await context.GetHostBridgeAsync().ConfigureAwait(false),
                await SessionCwd.ResolveAsync(context).ConfigureAwait(false));
        })
    {
    }

    internal GitMessageHandler(
        MessageSender sender,
        Func<string?, Task<(ISessionBridge Bridge, string? Cwd)?>> resolveSession)
    {
        _sender = sender;
        _resolveSession = resolveSession;
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        foreach (var route in Methods)
        {
            var frontendMethod = route.Key;
            var capabilityMethod = route.Value;
            register(frontendMethod, payload => ForwardAsync(frontendMethod, capabilityMethod, payload));
        }
    }

    private async Task ForwardAsync(string frontendMethod, string capabilityMethod, JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionId = ids.RoutingSessionId;
        GitProxyResult outcome;

        // A "sessionId"/"sessionManagerId" key present but not a usable string (wrong JSON type,
        // or blank) is a malformed request, not an absent one — fail closed instead of silently
        // resolving against the local session, which is what RoutingSessionId(null) would do.
        if (sessionId is null && HasMalformedSessionField(payload))
        {
            outcome = new GitProxyResult(null, "Invalid sessionId");
        }
        else try
        {
            var session = await _resolveSession(sessionId).ConfigureAwait(false);
            var cwd = JsonPayload.String(payload, "cwd") ?? session?.Cwd;
            outcome = session is null
                ? new GitProxyResult(null, sessionId is null
                    ? "No session bridge available"
                    : "Session not found")
                : cwd is null
                    // The session could not say where it is — a dead or still-connecting bridge.
                    // Reporting that beats running git in whatever directory happened to be
                    // lying around: the wrong repository answers just as confidently.
                    ? new GitProxyResult(null, "Session working directory unavailable")
                    : await new GitProxy(session.Value.Bridge) { Window = Window }
                        .InvokeAsync(capabilityMethod, payload, cwd, GuiRequestCancellation.Token)
                        .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (GuiRequestCancellation.Token.IsCancellationRequested)
        {
            // The user cancelled it (rpc:cancel): the page knows, and the bridge has told the session server.
            throw;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[GitMessageHandler] {capabilityMethod} failed: {ex.Message}");
            outcome = new GitProxyResult(null, ErrorSanitizer.IsUserFacing(ex) ? ex.Message : "Git request failed");
        }

        var response = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (outcome.Payload is { ValueKind: JsonValueKind.Object } result)
        {
            foreach (var property in result.EnumerateObject())
                response[property.Name] = property.Value.Clone();
        }
        else if (outcome.Payload is { } scalar)
        {
            response["result"] = scalar.Clone();
        }

        if (outcome.Error is not null)
            response["error"] = outcome.Error;
        // The routing id under the name the git client matches on; ReplyAs echoes the rest of the
        // request's ids (both correlation spellings included) without overwriting it.
        if (sessionId is not null)
            response["sessionId"] = sessionId;

        _sender.ReplyAs(ResultEvent(frontendMethod), ids, response);
    }

    private static string ResultEvent(string frontendMethod)
    {
        if (frontendMethod == "git:commitDetail")
            return "git:commitDetailData";
        if (frontendMethod.StartsWith("git:bisect:", StringComparison.Ordinal))
            return "git:bisect:result";
        return $"{frontendMethod}:result";
    }

    private static bool HasMalformedSessionField(JsonElement payload) =>
        payload.ValueKind == JsonValueKind.Object
        && (IsPresentAndNotUsableString(payload, "sessionId")
            || IsPresentAndNotUsableString(payload, "sessionManagerId"));

    private static bool IsPresentAndNotUsableString(JsonElement payload, string name) =>
        payload.TryGetProperty(name, out var value)
        && (value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()));
}
