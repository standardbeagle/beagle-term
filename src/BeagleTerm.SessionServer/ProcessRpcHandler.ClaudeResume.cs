using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.Lifetimes;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Branches;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>
/// <c>process.claudeResume</c>: a <c>/claude</c> chat on an earlier conversation, picked in the resume list
/// (docs/design/chat-threads.md, 4.6). One conversation has one CLI, the folder is the conversation's own or one the user
/// chose, and it counts as resumed only once its CLI proved to have it: tests/Statewalk/models/claude-resume-list.kdl.
/// </summary>
internal sealed partial class ProcessRpcHandler
{
    /// <summary>The refusal reasons a window acts on (<c>data.reason</c>).</summary>
    internal static class ResumeRefusals
    {
        public const string NotFound = "conversation-not-found";
        public const string NotResumed = "not-resumed";
        public const string FolderGone = "folder-gone";
        public const string NoWorktree = "no-worktree";
        public const string NoRoom = "no-room";
    }

    /// <summary>A resume refused, in words for the user.</summary>
    private sealed class ResumeRefusedException(string reason, string message) : Exception(message)
    {
        public string Reason { get; } = reason;
    }

    /// <summary>This host's conversations; the capability that lists them and what is resumed here are read the same way.</summary>
    internal ClaudeConversationList Conversations { get; private set; } = null!;
    private ClaudeConversationLinks _links = null!;
    private ClaudeThreadHost _threadHost = null!;

    /// <summary>The chats whose CLI has yet to prove that it has its conversation: true once it did, false when it named another.</summary>
    private readonly ConcurrentDictionary<string, (string SessionId, TaskCompletionSource<bool> Proof)> _unproven = new(StringComparer.Ordinal);

    private void InitClaudeResume()
    {
        _links = new ClaudeConversationLinks(_transcripts);
        Conversations = new ClaudeConversationList { ProjectsRoot = () => ClaudeProjectsRoot(), Links = _links, HolderOf = WhereItIs };
        Register("process.claudeResume", RpcWork.NewWork, HandleClaudeResume);
    }

    /// <summary>Where <paramref name="sessionId"/> is now, for the list and for a window that asks to resume it; null: nowhere.</summary>
    private ClaudeConversationHolder? WhereItIs(string sessionId)
    {
        if (ConversationHolderOf(sessionId) is { } held)
            return new(held.Kind switch
            {
                ConversationHolderKind.Handover => ClaudeConversationStates.Terminal,
                ConversationHolderKind.Resting => ClaudeConversationStates.Resting,
                _ => ClaudeConversationStates.Starting,
            }, held.ChatId.Length == 0 ? null : held.ChatId);
        return LiveOn(sessionId) is { } live
            ? new(IsClaudeChat(live) ? ClaudeConversationStates.Open : ClaudeConversationStates.Terminal, live.Id) : null;
    }

    /// <summary>
    /// <c>process.claudeResume {sessionManagerId, sessionId, command, args, cwd, folder?}</c>. <c>command</c> and <c>args</c> are those
    /// the window would start a new chat with, <c>cwd</c> is the asking chat's folder. <c>folder</c>: absent, the conversation's own;
    /// <c>project</c>, the project's main folder; <c>recreate</c>, its worktree made again from its branch; <c>copy</c>, a copy of the
    /// conversation in a new worktree; <c>fork</c>, a copy in the same folder. Answers <c>{status}</c>: <c>resumed</c> with <c>chatProcessId</c>; <c>elsewhere</c> with who
    /// has it; <c>folder-gone</c> with what can be chosen. A refusal carries a reason, and leaves no CLI behind.
    /// </summary>
    private async Task HandleClaudeResume(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var sessionId = request.GetStringParam("sessionId")?.ToLowerInvariant();
        var folder = request.GetStringParam("folder");
        string?[] args = request.GetParam("args") is { ValueKind: JsonValueKind.Array } given
            ? [.. given.EnumerateArray().Select(a => a.ValueKind == JsonValueKind.String ? a.GetString() : null)] : [];
        if (!ClaudeTurnTail.IsUuid(sessionId) || folder is not (null or "project" or "recreate" or "copy" or "fork")
            || request.GetStringParam("sessionManagerId") is not { } smId || !_sessionManagers.TryGetValue(smId, out var sm)
            || request.GetStringParam("cwd") is not { } asker || !Path.IsPathFullyQualified(asker) || args.Contains(null)
            || ClaudeTerminalToChat.ChatArgv([request.GetStringParam("command") ?? "", .. args.OfType<string>()], sessionId!) is not { } argv)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Missing or invalid parameter", ct);
            return;
        }
        try
        {
            var found = await Task.Run(() => Conversations.Find(sessionId!), ct);
            if (folder is not ("copy" or "fork")) await UntilEndedAsync(sessionId!, ct);
            // An open one that was never written to has no file yet; it is still somewhere.
            if (folder is not ("copy" or "fork") && WhereItIs(sessionId!) is { } holder)
            {
                await client.ReplyAsync(request, new { status = "elsewhere", state = holder.State, processId = holder.ProcessId,
                    sessionManagerId = holder.ProcessId is { } id && _processIndex.TryGetValue(id, out var at) ? at.Model.SessionManagerId : null }, ct);
                return;
            }
            if (found is not { } conversation)
                throw new ResumeRefusedException(ResumeRefusals.NotFound, "This computer has no such Claude conversation.");
            await (folder switch
            {
                "copy" => CopyConversationAsync(client, request, sm, sessionId!, conversation, argv, asker, ct),
                "fork" => ForkConversationAsync(client, request, sm, sessionId!, conversation, argv, ct),
                _ => ResumeConversationAsync(client, request, sm, sessionId!, conversation, argv, asker, folder, ct),
            });
        }
        catch (ResumeRefusedException refused)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, refused.Message, new { reason = refused.Reason }, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "process.claudeResume", ex, ct);
        }
    }

    /// <summary>How long a chat that was just closed may take to be gone; one that takes longer is still where the conversation is.</summary>
    internal static readonly TimeSpan EndingLimit = TimeSpan.FromSeconds(20);

    /// <summary>
    /// A chat or terminal on <paramref name="sessionId"/> that was told to end is no place to go to, and no second CLI starts beside it:
    /// this waits until it is gone.
    /// </summary>
    private async Task UntilEndedAsync(string sessionId, CancellationToken ct)
    {
        if (ConversationHolderOf(sessionId) is not null || LiveOn(sessionId) is not { Stopped: true } ending) return;
        try { await ending.ExitSettled.WaitAsync(EndingLimit, ct); }
        catch (TimeoutException) { ServerLog.Log($"process.claudeResume: {ending.Id} was told to end and still runs"); }
    }

    private async Task ResumeConversationAsync(ServerClient client, JsonRpcRequest request, SessionManagerInstance sm, string sessionId,
        (string File, string Cwd, ClaudeConversationFacts Facts) conversation, IReadOnlyList<string> argv, string asker, string? folder, CancellationToken ct)
    {
        var cwd = conversation.Cwd;
        ClaudeConversationLink? chosen = null;
        BacklogWorktree? made = null;
        if (!Directory.Exists(cwd))
        {
            var gone = await GoneFolderAsync(sessionId, conversation.Cwd, conversation.Facts, asker, ct);
            if (folder is null)
            {
                await client.ReplyAsync(request, new
                {
                    status = "folder-gone", cwd, branch = gone.Branch,
                    canRecreate = gone.CanRecreate, project = gone.Project,
                }, ct);
                return;
            }
            var known = _links.Get(sessionId);
            if (folder == "project")
            {
                cwd = gone.Project ?? throw new ResumeRefusedException(ResumeRefusals.FolderGone, "The project's folder is gone too.");
                chosen = new ClaudeConversationLink(sessionId, cwd, cwd) { Parent = known?.Parent, Name = known?.Name };
            }
            else
            {
                if (!gone.CanRecreate) throw new ResumeRefusedException(ResumeRefusals.FolderGone, "Its branch is gone or in use, so the worktree cannot be made again.");
                made = await RecreateWorktreeAsync(sessionId, gone.Project!, gone.Root!, gone.Branch!, gone.Registered, ct);
                if (!Directory.Exists(cwd))
                {
                    cwd = made.Path;
                    chosen = new ClaudeConversationLink(sessionId, cwd, gone.Project!) { Parent = known?.Parent, Name = known?.Name, Root = made.Path, Branch = made.Branch, BaseSha = made.BaseSha };
                }
            }
        }

        if (TakeConversation(sessionId, out var start) is { } refusal)
            throw new ResumeRefusedException(HandoverRefusals.ConversationInTerminal, refusal);
        using (start)
        {
            // Whoever started it since the first look is among the live ones by now: they are only let go of the reservation then.
            if (LiveOn(sessionId) is not null)
                throw new ResumeRefusedException(HandoverRefusals.ConversationInTerminal, "This conversation was just opened elsewhere.");
            var chat = await StartProvenAsync(sm, argv, cwd, conversation.File, sessionId, ct);
            if (chosen is not null)
            {
                // Not kept, the list asks for the folder again the next time.
                try { await _links.MoveToAsync(chosen); }
                catch (Exception ex) { RpcErrorScrub.LogFault("process.claudeResume link", ex); }
            }
            // A thread counts among the agents again; what the user starts by hand is never refused for it.
            if (_links.Get(sessionId)?.Parent is not null) ThreadSlots?.Hold(chat.Id);
            await ReplyResumedAsync(client, request, sm, chat, sessionId, cwd, ct);
        }
    }

    /// <summary>The conversation goes on twice: the original as it is, and a copy of it in a worktree of its own.</summary>
    private async Task CopyConversationAsync(ServerClient client, JsonRpcRequest request, SessionManagerInstance sm, string sessionId,
        (string File, string Cwd, ClaudeConversationFacts Facts) conversation, IReadOnlyList<string> argv, string asker, CancellationToken ct)
    {
        var from = Directory.Exists(conversation.Cwd) ? conversation.Cwd
            : (await GoneFolderAsync(sessionId, conversation.Cwd, conversation.Facts, asker, ct)).Project
                ?? throw new ResumeRefusedException(ResumeRefusals.FolderGone, "The project's folder is gone, so there is nothing to make a worktree of.");
        var copyId = Guid.NewGuid().ToString("D");
        if (ThreadSlots?.TryTake(copyId) is { } wait)
        {
            // The user is told and asks again: nothing waits here for a turn.
            ThreadSlots.Free(copyId);
            throw new ResumeRefusedException(ResumeRefusals.NoRoom, wait);
        }
        ChatThreadPlace? place = null;
        IBacklogGrant? grant = null;
        var kept = false;
        var mayRun = false;
        try
        {
            try { place = await _threadHost.CreateInAsync(from, sessionId); }
            catch (ChatQueueRefusedException) { throw new ResumeRefusedException(ResumeRefusals.NoWorktree, "A new worktree could not be made of this folder."); }
            if (ThreadSlots is { } slots)
            {
                try { grant = await slots.BookAsync(ct); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    ServerLog.Log($"process.claudeResume: no room booked ({ex.GetType().Name})");
                    throw new ResumeRefusedException(ResumeRefusals.NoRoom, ChatQueuePauses.NoRoom);
                }
                if (slots.NothingStarts is { } ends) throw new ResumeRefusedException(ResumeRefusals.NoRoom, ends);
            }
            // Before there is a copy: its folder is known however this daemon ends.
            await _links.SaveAsync(new ClaudeConversationLink(copyId, place.Cwd, RepoIdentityResolver.Resolve(from).MainRoot ?? place.Checkout)
                { Parent = sessionId, Root = place.Root, Branch = place.Branch, BaseSha = place.BaseSha });
            List<string> copyArgv = [.. ThreadArgv(argv, argv, CopyNote(place, from)), "--resume", sessionId, "--fork-session", "--session-id", copyId];
            var chat = await StartProvenAsync(sm, copyArgv, place.Cwd, conversation.File, copyId, ct, mayRun: () => mayRun = true);
            kept = true;
            grant?.Bind(chat.Id);
            grant = null;
            ThreadSlots?.HandOver(copyId, chat.Id);
            await ReplyResumedAsync(client, request, sm, chat, copyId, place.Cwd, ct);
        }
        finally
        {
            if (!kept)
            {
                grant?.Release("the copy did not start");
                ThreadSlots?.Free(copyId);
                // A CLI that may still run keeps its folder, and the list what is known of it.
                if (mayRun) ServerLog.Log($"process.claudeResume: the copy {copyId} may still run, so its worktree stays");
                else try { await _links.ForgetAsync(copyId); }
                catch (Exception ex) { RpcErrorScrub.LogFault("process.claudeResume forget", ex); }
                if (place is not null && !mayRun)
                {
                    try { await _threadHost.DiscardAsync(place); }
                    catch (Exception ex) { RpcErrorScrub.LogFault("process.claudeResume discard", ex); }
                }
            }
        }
    }

    /// <summary>
    /// The conversation goes on twice in one folder, as Claude's own <c>--fork-session</c> does it: the original as it is, and a copy.
    /// The user starts it by hand and shares the folder knowingly, so it takes none of the threads' places.
    /// </summary>
    private async Task ForkConversationAsync(ServerClient client, JsonRpcRequest request, SessionManagerInstance sm, string sessionId,
        (string File, string Cwd, ClaudeConversationFacts Facts) conversation, IReadOnlyList<string> argv, CancellationToken ct)
    {
        var cwd = conversation.Cwd;
        if (!Directory.Exists(cwd)) throw new ResumeRefusedException(ResumeRefusals.FolderGone, "Its folder is gone. Resume it to choose where it goes on.");
        var forkId = Guid.NewGuid().ToString("D");
        var known = _links.Get(sessionId);
        // The project the original is listed in: its folder alone does not name it when that is a worktree of a removed checkout.
        var checkout = known?.Checkout ?? (await Conversations.ProjectAsync(cwd, ct)).Main;
        // Before there is a fork: where it came from is known however this daemon ends.
        await _links.SaveAsync(new ClaudeConversationLink(forkId, cwd, checkout) { Parent = sessionId, Root = known?.Root, Branch = known?.Branch, BaseSha = known?.BaseSha });
        var kept = false;
        var mayRun = false;
        try
        {
            var chat = await StartProvenAsync(sm, [.. argv, "--fork-session", "--session-id", forkId], cwd, conversation.File, forkId, ct, mayRun: () => mayRun = true);
            kept = true;
            await ReplyResumedAsync(client, request, sm, chat, forkId, cwd, ct);
        }
        finally
        {
            if (!kept && !mayRun)
            {
                try { await _links.ForgetAsync(forkId); }
                catch (Exception ex) { RpcErrorScrub.LogFault("process.claudeResume forget", ex); }
            }
        }
    }

    /// <summary>What the copy's agent is told. No quotes: a Windows <c>claude.cmd</c> mangles them.</summary>
    private static string CopyNote(ChatThreadPlace place, string from) =>
        $"This conversation is a copy of an earlier one, which goes on separately in {from}. "
        + $"You work in your own copy of the project now, a git worktree on the branch {place.Branch}, in {place.Cwd}. "
        + "Paths from earlier in the conversation name the other folder: do not change files there."
        + (place.Uncommitted > 0 ? $" That project has {place.Uncommitted} uncommitted files that are not in your copy." : "");

    private const string CouldNotResume = "Claude could not resume this conversation. Nothing in it was changed.";

    /// <summary>
    /// Starts a chat on a conversation and returns once its CLI proved to have it. Else no CLI is left and
    /// <see cref="ResumeRefusedException"/> says so: a fresh conversation is never passed off as the one asked for.
    /// </summary>
    /// <param name="mayRun">Called when nobody can say that the CLI is gone.</param>
    private async Task<ManagedProcess> StartProvenAsync(SessionManagerInstance sm, IReadOnlyList<string> argv, string cwd, string file,
        string sessionId, CancellationToken ct, Action? mayRun = null)
    {
        var proof = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        ManagedProcess? chat = null;
        var proven = false;
        try
        {
            chat = await StartChatOnConversationAsync(sm, argv, cwd, ConversationSeed(file, sessionId), adoptQueueOf: null, ct,
                beforeReading: started => _unproven[started.Id] = (sessionId, proof));
            // The CLI says nothing before it is spoken to; its answer to this is what proves that it has the conversation.
            try { new ClaudeChatProcesses(this).Write(chat.Id, ClaudeChatQueueAgent.InitializeRequest(), turnStart: false); }
            catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException)
            {
                // A CLI that refuses the conversation can be gone before it is spoken to: the same answer as its exit below.
                ServerLog.Log($"process.claudeResume: not spoken to ({ex.GetType().Name})");
                throw new ResumeRefusedException(ResumeRefusals.NotResumed, CouldNotResume);
            }
            var timeout = Task.Delay(ThreadWakeTimeout, ActivityClock, ct);
            var first = await Task.WhenAny(proof.Task, chat.ExitSettled, timeout);
            ct.ThrowIfCancellationRequested();
            proven = proof.Task is { IsCompletedSuccessfully: true, Result: true };
            if (!proven)
                throw new ResumeRefusedException(ResumeRefusals.NotResumed, first == timeout
                    ? "Claude did not answer in time, so the conversation was not resumed. Nothing in it was changed."
                    : CouldNotResume);
            _claudeQueue.Resumed(chat.Id, sessionId);
            return chat;
        }
        catch (ExecutableNotFoundException ex) { throw new ResumeRefusedException(ResumeRefusals.NotResumed, ex.Message); }
        catch (PtyHost.PtyHostSpawnUnsureException ex)
        {
            mayRun?.Invoke();
            throw new ResumeRefusedException(PtyHost.PtyHostSpawnUnsureException.Reason, ex.Message);
        }
        finally
        {
            if (chat is not null)
            {
                _unproven.TryRemove(chat.Id, out _);
                if (!proven && !await EndUnprovenAsync(chat)) mayRun?.Invoke();
            }
        }
    }

    /// <summary>Ends a CLI that did not prove its conversation, and what was kept of its chat: nobody ever saw it. False: it may still run.</summary>
    private async Task<bool> EndUnprovenAsync(ManagedProcess chat)
    {
        try
        {
            var end = await EndProcessAsync(chat, CancellationToken.None);
            await ForgetChatQueueAsync(chat.Id, CancellationToken.None);
            return end != PtyTermination.Outcome.Unconfirmed;
        }
        catch (Exception ex)
        {
            RpcErrorScrub.LogFault("process.claudeResume end", ex);
            return false;
        }
    }

    /// <summary>A fact of a chat's stream: does its CLI have the conversation it was started on?</summary>
    private void OnResumeFact(string chatId, ClaudeFact fact)
    {
        if (!_unproven.TryGetValue(chatId, out var start)) return;
        if (fact.Kind == ClaudeFactKind.Init) start.Proof.TrySetResult(string.Equals(fact.Id, start.SessionId, StringComparison.OrdinalIgnoreCase));
        // It does not get as far as an answer when --resume failed.
        else if (fact.Kind == ClaudeFactKind.Answered) start.Proof.TrySetResult(fact.Detail is null);
    }

    private static Task ReplyResumedAsync(ServerClient client, JsonRpcRequest request, SessionManagerInstance sm, ManagedProcess chat,
        string sessionId, string cwd, CancellationToken ct)
    {
        ServerLog.Log($"process.claudeResume: chat {chat.Id} session={sessionId}");
        return client.ReplyAsync(request, new { status = "resumed", chatProcessId = chat.Id, sessionManagerId = sm.Id, sessionId, cwd }, ct);
    }

    /// <summary>What can be done about a conversation whose folder is gone. <c>Project</c> null: its project is not known, or gone too.</summary>
    private async Task<(string? Project, string? Root, string? Branch, bool CanRecreate, bool Registered)> GoneFolderAsync(string sessionId, string cwd,
        ClaudeConversationFacts facts, string asker, CancellationToken ct)
    {
        var link = _links.Get(sessionId);
        var project = await Conversations.ProjectAsync(link?.Checkout ?? asker, ct);
        if ((link is null && !project.Holds(facts.Cwd)) || !Directory.Exists(project.Main)) return (null, null, facts.Branch, false, false);
        // git remembers a worktree whose folder was removed until it is pruned.
        var trees = await RepositoryGit.WorktreesAsync(project.Main, ct);
        var listed = trees?.FirstOrDefault(t => ClaudeConversationList.Inside(t.Path, cwd) && t.Path != project.Main);
        // Only where a worktree was: a folder that went missing inside the project's own checkout is none.
        var root = link?.Root ?? listed?.Path ?? GitBacklogWorktrees.WorktreeHolding(project.Main, cwd);
        var branch = link?.Branch ?? listed?.Branch ?? facts.Branch;
        // No answer from git says nothing about who has the branch.
        var free = trees is not null && root is not null && branch is not null && !Directory.Exists(root) && !File.Exists(root)
            && !trees.Any(t => t.Branch == branch && Directory.Exists(t.Path))
            && (await RepositoryGit.RunAsync(project.Main, ["show-ref", "--verify", "--quiet", "refs/heads/" + branch], ct)).ExitCode == 0;
        return (project.Main, root, branch, free, trees?.Any(t => t.Path == root) == true);
    }

    private async Task<BacklogWorktree> RecreateWorktreeAsync(string sessionId, string project, string root, string branch, bool registered, CancellationToken ct)
    {
        // Forced only past git's own memory of this removed folder. Else git itself refuses a branch that is in use elsewhere.
        ProcessRunner.BoundedResult add;
        try
        {
            // A branch nobody put down the owner of may be the user's: made for this conversation is only its folder.
            var isKnown = Lifetimes is null || await RepositoryGit.CommonAsync(project, ct) is { } repository && Lifetimes.Store.Get(Thing.Branch(repository, branch)) is not null;
            var (owner, end) = isKnown ? (LifetimeOwner.Session(sessionId), LifetimeEnd.Merged) : (LifetimeOwner.User, LifetimeEnd.Outlives("its branch was there before"));
            add = await new WorktreeCreation(project, branch, owner, end) { Path = root, BranchExists = true, MayBeListed = registered }
                .MakeAsync(Lifetimes?.Store, ct);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            RpcErrorScrub.LogFault("process.claudeResume worktree", ex);
            throw new ResumeRefusedException(ResumeRefusals.NoWorktree, "The worktree could not be made again.");
        }
        if (add.ExitCode != 0)
        {
            ServerLog.Log($"process.claudeResume: git worktree add: {add.Stderr.Trim()}");
            throw new ResumeRefusedException(ResumeRefusals.NoWorktree, "git could not make the worktree again.");
        }
        var head = await RepositoryGit.RunAsync(root, ["rev-parse", "HEAD"], ct);
        return new BacklogWorktree(root, branch, head.Stdout.Trim(), project);
    }

    /// <summary>A thread's CLI named its conversation: from here the resume list knows which one it came from, and its folder.</summary>
    private void LinkThread(string chatId, ClaudeFact fact)
    {
        if (fact is not { Kind: ClaudeFactKind.Init, Id: { } sessionId } || !ClaudeTurnTail.IsUuid(sessionId) || _links.Get(sessionId) is not null
            || _chatQueue.ParentOf(chatId) is not { } parent) return;
        var parentId = _claudeQueue.SessionIdOf(parent.ChatId) ?? _rests.Get(parent.ChatId)?.SessionId;
        if (parentId is null) return; // its next init tells
        _ = Task.Run(async () =>
        {
            try
            {
                var thread = parent.Thread;
                await _links.SaveAsync(new ClaudeConversationLink(sessionId, thread.Cwd, RepoIdentityResolver.Resolve(thread.Cwd).MainRoot ?? thread.Cwd)
                    { Parent = parentId, Root = thread.Root, Branch = thread.Branch, BaseSha = thread.BaseSha });
            }
            catch (Exception ex) { RpcErrorScrub.LogFault("claude thread link", ex); }
        });
    }
}
