using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.Lifetimes;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Branches;
using BeagleTerm.SessionServer.Secrets;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// A <c>/claude</c> chat's threads (docs/design/chat-threads.md): the folder a thread works in, and the spawn that starts
/// one. The window starts it as any chat, with <c>process.spawn {threadOf, threadItem}</c> naming the message it is for;
/// the daemon decides the folder and hands the message over once the agent runs (<see cref="ChatQueueService"/>).
/// </summary>
internal sealed partial class ProcessRpcHandler
{
    /// <summary>
    /// Runs <paramref name="start"/>, which is given the account folder and reports the process it started. For a thread the message is claimed first, so
    /// two windows cannot start it twice, and goes back to its chat however the start ends without an agent.
    /// </summary>
    private async Task StartForThreadAsync(ServerClient client, JsonRpcRequest request,
        Func<JsonRpcRequest, Action<ManagedProcess>?, string?, Task> start, CancellationToken ct)
    {
        if (request.GetStringParam("threadOf") is not { Length: > 0 } chatId || request.GetStringParam("threadItem") is not { Length: > 0 } itemId)
        {
            await start(request, null, null);
            return;
        }
        // The message is the chat's: only who may send into the chat may take it out.
        if (_processIndex.TryGetValue(chatId, out var chat)
            && await OwnershipGuard.RefuseIfForeignAsync(client, request, chat.GuardedBy, ct, SubjectOf(chat)))
            return;
        if (await _chatQueue.ClaimThreadAsync(chatId, itemId) is not { } place)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                "That prompt is no longer waiting to start a thread", new { reason = "thread-gone" }, ct);
            return;
        }

        ManagedProcess? started = null;
        var back = ChatQueuePauses.ThreadNotStarted;
        try
        {
            // An agent of its own: on the account picked for agents, not on its chat's.
            var (account, none) = AgentAccounts is { } accounts ? await accounts.PickAsync(ct) : (null, null);
            var reason = "no-account";
            // Its folder is a worktree made here, whatever part of it the thread works in.
            if (none is null && !IsNormalClaude(account) && await PrepareClaudeAsync(account, place.Root, own: true, ct) is { } unready)
                (none, reason) = (unready.Reason, "account-not-ready");
            if (none is null) await start(AsThread(request, chat, place), managed => started = managed, account);
            else
            {
                back = none;
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, none, new { reason }, ct);
            }
        }
        finally
        {
            if (started is null || !IsClaudeChat(started))
                await _chatQueue.ReleaseThreadAsync(chatId, itemId, place, back);
            else if (!await _chatQueue.TakeThreadAsync(chatId, itemId, place, started.Id))
            {
                // Undone while it started: an agent with nothing to do, that nobody asked for any more.
                ServerLog.Log($"process.spawn: the message for thread {started.Id} went back to {chatId}; ending it");
                await EndProcessAsync(started, CancellationToken.None);
                await ForgetChatQueueAsync(started.Id, CancellationToken.None);
            }
        }
    }

    /// <summary>The spawn, in the thread's own folder and set up as its chat is, whatever the window named.</summary>
    private static JsonRpcRequest AsThread(JsonRpcRequest request, ManagedProcess? chat, ChatThreadPlace place)
    {
        var p = JsonNode.Parse(request.Params!.Value.GetRawText())!.AsObject();
        p["cwd"] = place.Cwd;
        p.Remove("cwdOf");
        List<string> asked = [p["command"]?.GetValue<string>() ?? "claude",
            .. p["args"] is JsonArray args ? args.Select(a => a!.GetValue<string>()) : []];
        var argv = ThreadArgv(chat is null ? asked : [chat.Model.Command, .. chat.Model.Args], asked, ThreadNote(place));
        p["command"] = argv[0];
        p["args"] = new JsonArray(argv.Skip(1).Select(a => (JsonNode)a).ToArray());
        return request with { Params = JsonSerializer.SerializeToElement(p) };
    }

    /// <summary>What the thread's agent is told beside the message. No quotes: a Windows <c>claude.cmd</c> mangles them.</summary>
    private static string ThreadNote(ChatThreadPlace place) =>
        "The user started this conversation from another chat in the same project, for one separate request. "
        + $"You work in your own copy of the project, a git worktree on the branch {place.Branch}."
        + (place.Uncommitted > 0 ? $" The project folder has {place.Uncommitted} uncommitted files that are not in your copy." : "");

    /// <summary>
    /// The thread's command line: the flags its chat was started with (never the chat's conversation), at the model, effort and
    /// permission level the chat has NOW, which only the window's <paramref name="asked"/> says, and the note. The effort <c>default</c> is none: the CLI's own.
    /// </summary>
    internal static IReadOnlyList<string> ThreadArgv(IReadOnlyList<string> chat, IReadOnlyList<string> asked, string note)
    {
        var from = ClaudeResumeArgv.UserFlags(chat, keepPrint: true) ?? ClaudeResumeArgv.UserFlags(asked, keepPrint: true) ?? [.. asked];
        string? Asked(string flag)
        {
            for (var i = 1; i + 1 < asked.Count; i++) if (asked[i] == flag) return asked[i + 1];
            return null;
        }
        var model = Asked("--model");
        var mode = Asked("--permission-mode");
        var effort = Asked("--effort");
        var argv = new List<string>();
        for (var i = 0; i < from.Count; i++)
        {
            var a = from[i];
            if (model is not null && a.StartsWith("--model=", StringComparison.Ordinal)) continue;
            if (effort is not null && a.StartsWith("--effort=", StringComparison.Ordinal)) continue;
            // The level the chat is at now replaces the one it was started with, in either spelling.
            if (mode is not null && (a == "--dangerously-skip-permissions" || a.StartsWith("--permission-mode=", StringComparison.Ordinal))) continue;
            if ((model is not null && a == "--model") || (mode is not null && a == "--permission-mode")
                || (effort is not null && a == "--effort")) { i++; continue; }
            // The user's own addition to the prompt stays: the CLI takes the option once.
            if (a == "--append-system-prompt" && i + 1 < from.Count) { note = from[++i] + "\n\n" + note; continue; }
            argv.Add(a);
        }
        if (model is not null) argv.AddRange(["--model", model]);
        if (mode is not null) argv.AddRange(["--permission-mode", mode]);
        if (effort is not null and not "default") argv.AddRange(["--effort", effort]);
        argv.AddRange(["--append-system-prompt", note]);
        return argv;
    }

    /// <summary>
    /// <c>process.threadDiff {processId, itemId}</c>: what the thread of that chat changed, for Review changes. The folder is
    /// the one the daemon recorded for the thread, never one the caller names.
    /// </summary>
    private async Task HandleThreadDiff(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.GetStringParam("processId") is not { Length: > 0 } processId || request.GetStringParam("itemId") is not { Length: > 0 } itemId)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Missing required 'processId' and/or 'itemId' parameter", ct);
            return;
        }
        try
        {
            if (_chatQueue.ThreadOf(processId, itemId) is not { Root: { Length: > 0 } root, BaseSha: { Length: > 0 } baseSha } thread)
            {
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "That thread's changes are not known here.", ct);
                return;
            }
            if (await ChatThreadGit.DiffAsync(root, baseSha, ct) is not { } change)
            {
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                    "The thread's folder could not be read. It may have been removed.", ct);
                return;
            }
            await client.ReplyAsync(request, new { diff = SecretText.Redact(change.Diff), truncated = change.Truncated, branch = thread.Branch }, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "process.threadDiff", ex, ct);
        }
    }

    /// <summary>
    /// <c>process.threadHint {processId, text}</c>: whether text the user is still typing looks like separate work. Answered
    /// <c>{title}</c>, null when it does not or nothing is judged. The window asks only where the user switched this on; it
    /// cancels the question when the text changes.
    /// </summary>
    private async Task HandleThreadHint(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.GetStringParam("processId") is not { Length: > 0 } processId || request.GetStringParam("text") is not { Length: > 0 } text)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Missing required 'processId' and/or 'text' parameter", ct);
            return;
        }
        if (!_processIndex.TryGetValue(processId, out var managed) || !IsClaudeChat(managed))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "This is not a running /claude chat.", ct);
            return;
        }
        // The answer comes from this conversation and costs a model call: the holding window's to ask, as its queue is.
        if (await OwnershipGuard.RefuseIfForeignAsync(client, request, managed.GuardedBy, ct, SubjectOf(managed))) return;
        try
        {
            await client.ReplyAsync(request, new { title = await _chatQueue.DraftTitleAsync(processId, text, ct) }, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "process.threadHint", ex, ct);
        }
    }

    /// <summary>Folders made for a thread that is not listed yet, and when.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> _newThreadFolders = new(StringComparer.Ordinal);
    private static readonly TimeSpan NewThreadFolderKept = TimeSpan.FromMinutes(10);

    private bool KeepNewThreadFolder(BacklogWorktree planned)
    {
        _newThreadFolders[planned.Path] = ActivityClock.GetUtcNow().UtcDateTime;
        return true;
    }

    /// <summary>Where a thread works, or will once somebody writes to it: its agent is stopped after a short rest, and its folder must be there when it wakes.</summary>
    internal IEnumerable<string> ThreadFolders()
    {
        var before = ActivityClock.GetUtcNow().UtcDateTime - NewThreadFolderKept;
        foreach (var (path, at) in _newThreadFolders)
            if (at < before) _newThreadFolders.TryRemove(path, out _);
        return [.. _newThreadFolders.Keys, .. _chatQueue.ThreadFolders(), .. _rests.ChatIds().Select(id => _rests.Get(id)?.Cwd).OfType<string>()];
    }

    /// <summary>Makes and removes threads' folders, and stops their agents.</summary>
    private sealed class ClaudeThreadHost(ProcessRpcHandler handler) : IChatThreadHost
    {
        /// <summary>A thread's folder outlives its chat while it has work that is not on main.</summary>
        private GitBacklogWorktrees Worktrees(LifetimeOwner owner) => new(GitBacklogWorktrees.ThreadPrefix) { Lifetimes = handler.Lifetimes, Owner = owner };

        public async Task<ChatThreadPlace> CreateAsync(string chatId)
        {
            if (!handler.TryGetLiveProcess(chatId, out var chat) || chat.LaunchCwd is not { Length: > 0 } cwd)
                throw new ChatQueueRefusedException("The chat is not running, so its folder is not known. The prompt is still here.");
            return await CreateForAsync(LifetimeOwner.Terminal(chatId), cwd).ConfigureAwait(false);
        }

        /// <summary>A new worktree of the project <paramref name="cwd"/> is in, and the same place in it.</summary>
        /// <param name="conversation">The conversation a copy of which goes on there.</param>
        public Task<ChatThreadPlace> CreateInAsync(string cwd, string conversation) => CreateForAsync(LifetimeOwner.Session(conversation), cwd);

        private async Task<ChatThreadPlace> CreateForAsync(LifetimeOwner owner, string cwd)
        {
            BacklogWorktree? made;
            // A name of its own: the folder of an undone request, or one a restart left behind, may still be there.
            try { made = await Worktrees(owner).CreateAsync(cwd, Guid.NewGuid().ToString("N")[..10], CancellationToken.None, handler.KeepNewThreadFolder).ConfigureAwait(false); }
            catch (Exception ex) when (ex is InvalidOperationException or BacklogWorktreeNotRecordedException or IOException)
            {
                // git's own first line names paths: for the log, not the reply.
                ServerLog.Log($"thread folder in {cwd}: {ex.Message}");
                throw new ChatQueueRefusedException(ChatQueuePauses.ThreadFailed);
            }
            // Two agents in one folder would overwrite each other's edits.
            if (made is null)
                throw new ChatQueueRefusedException("This folder is not in git, so a thread cannot get its own copy. The prompt is still here.");
            return await PlaceAsync(made, cwd).ConfigureAwait(false);
        }

        public async Task<bool> CanCreateAsync(string chatId)
        {
            if (!handler.TryGetLiveProcess(chatId, out var chat) || chat.LaunchCwd is not { Length: > 0 } cwd || !Directory.Exists(cwd)) return false;
            // A repository with nothing committed has nothing to make a copy of.
            var head = await RepositoryGit.RunAsync(cwd, ["rev-parse", "--verify", "--quiet", "HEAD"], CancellationToken.None).ConfigureAwait(false);
            return head.ExitCode == 0;
        }

        /// <summary>The chat's own place in the copy, and how much of the uncommitted work in the chat's checkout the copy lacks.</summary>
        private static async Task<ChatThreadPlace> PlaceAsync(BacklogWorktree made, string cwd)
        {
            var prefix = await RepositoryGit.RunAsync(cwd, ["rev-parse", "--show-prefix"], CancellationToken.None).ConfigureAwait(false);
            var inside = prefix.ExitCode == 0 ? Path.TrimEndingDirectorySeparator(Path.Combine(made.Path, prefix.Stdout.Trim())) : made.Path;
            // A folder with nothing committed in it is not in the copy.
            if (!Directory.Exists(inside)) inside = made.Path;
            var status = await RepositoryGit.RunAsync(cwd, ["status", "--porcelain"], CancellationToken.None).ConfigureAwait(false);
            var changed = status.ExitCode == 0 ? status.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length : 0;
            return new ChatThreadPlace(inside, made.Path, made.Branch, made.BaseSha, made.Checkout, changed);
        }

        public async Task DiscardAsync(ChatThreadPlace place)
        {
            var outcome = await Worktrees(LifetimeOwner.Server).CleanupAsync(
                new BacklogWorktree(place.Root, place.Branch, place.BaseSha, place.Checkout), CancellationToken.None).ConfigureAwait(false);
            if (outcome != "removed") ServerLog.Log($"thread folder on {place.Branch} {outcome}");
        }

        public Task<ChatThreadChanges?> ChangesAsync(string root, string baseSha) => ChatThreadGit.ChangesAsync(root, baseSha);

        public async Task StopAsync(string chatId)
        {
            if (handler._terminalHandovers.Holds(chatId))
                throw new ChatQueueRefusedException("The thread is open in a terminal. Stop it there first.");
            if (handler._claudeQueue.AdoptionPendingFor(chatId))
                throw new ChatQueueRefusedException("The thread is starting again. Try once it is up.");
            if (handler._rests.PhaseOf(chatId) is ClaudeRestPhase.Stopping or ClaudeRestPhase.Waking)
                throw new ChatQueueRefusedException("The thread is stopping or starting. Try again in a moment.");
            handler.ForgetRest(chatId);
            if (!handler.TryGetLiveProcess(chatId, out var managed)) return;
            // Its transcript stays: the thread's conversation is still the user's to read.
            if (await managed.TerminateAsync().ConfigureAwait(false) == PtyTermination.Outcome.Unconfirmed)
                throw new InvalidOperationException("its exit was not confirmed");
        }
    }
}
