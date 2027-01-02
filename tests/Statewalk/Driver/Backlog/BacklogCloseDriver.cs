using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using BeagleTerm.Capabilities;
using BeagleTerm.Sessions;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Branches;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/backlog-close.kdl against a BacklogService wired as the daemon wires it: to a ProcessRpcHandler that holds the item's claude terminal
/// (a <see cref="FeedPty"/>, a new one each time it is reopened), and to a BranchLedger over a real repository in which the item has a worktree. One test clock for all.
/// Two more items are in the same project: one whose agent works beside it all the time, in a worktree of its own, and one whose plan needs the first
/// one's work.
///
/// Bindings, each followed by one service tick and, but for those that say otherwise, one look at what may close:
///   prompt, stopDone, stopBehind  process.reportActivity, as <c>bctl activity hook</c> sends it with the terminal's own token
///   refuse                        the same, with Claude Code's PermissionDenied
///   commit, leaveFile, openRequest, settled   git in the worktree, a merge into main, and what GitHub answers
///   prompt, goesOnItself          before it a line into the terminal where its agent needs the user, or was reopened: the user's, or one the daemon typed
///   needsInput                    process.reportActivity without a hook, as <c>bctl activity report</c> sends it, and the hook of the tool that ran it
///   reopen                        BacklogService.ReopenAsync, as backlog.reopen calls it, and the SessionStart hook of the agent that went on
///   ask, message                  the answers of the notice store and the mailbox to "is there one?"
///   type, open                    a key of the user's, and a window's claim of the terminal
///   stayOpen, giveUp, handIn      BacklogService.StayOpen and SetLanding, as backlog.stayOpen and backlog.finish call them
///   promptUnsolved                prompt, after it was said that the task is not solved
///   over                          each of those taken back (a tick, no look)
///   branchBeside                  git: a worktree outside the usual folder, on a branch named for the item beside it, with a commit (a tick, no look)
///   nextStarts                    two minutes, then BacklogService.WatchAsync and a tick, without the look at what may close
///   minutesPass…, stayPasses      the test clock moves on in half minutes, with a tick and a look after each
/// A reminder is counted where the daemon would type it (BacklogService.AskAgent).
/// Observed: whether the terminal's program was ended, what the item says of it, how often its agent was reminded and whether it gave its closing word,
/// and whether the item that waits for it has started.
/// </summary>
sealed class BacklogCloseDriver : IScenarioDriver
{
    public const string Fixture = "backlog-one-close";
    private const string Said = "Merged and deployed.";
    private const string Project = "folder:/app";
    private const string Conversation = "claude:0b7c1f0e-5a43-4c1f-9d0e-7a1d52c0a911";

    private readonly ConcurrentDictionary<string, ServerClient> _clients = new();
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly ProcessRpcHandler _processes;
    private readonly Peer _self, _window;
    private readonly List<ManagedProcess> _terms = [];
    private FeedPty _pty = null!;
    private ManagedProcess _term = null!;
    private string _token = "";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sw-close-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly BacklogService _backlog;
    private string _item = "", _beside = "", _next = "";
    private bool _branchBeside;
    private string _keeps = "Nothing", _work = "OnMain";
    /// <summary>Reminders since the user, the agent or a reopening began anew.</summary>
    private int _reminders;
    /// <summary>What was said of its end when its last step began: the look at its folder after the end uses the word on the item up.</summary>
    private string _word = "None";
    /// <summary>Whether the last step ended with a look at what may close. Without one the item still says what kept it open before.</summary>
    private bool _looked;
    private int _files;
    private GitHubWork _requests = new(GitHubWorkStates.Ok);

    private string Checkout => Path.Combine(_root, "app");
    private BacklogItem Item => _backlog.Store.Get(_item)!;

    public BacklogCloseDriver()
    {
        Directory.CreateDirectory(Checkout);
        _processes = new ProcessRpcHandler(new(), _clients)
        {
            ActivityClock = _time, HostCpuOverride = _ => TimeSpan.Zero,
            UnreadMailOf = _ => _keeps == "Mail" ? 1 : 0, HasOpenQuestion = _ => _keeps == "Question",
        };
        _self = new Peer(_clients);
        _window = new Peer(_clients);
        var id = "sw-close-" + Guid.NewGuid().ToString("N")[..8];
        OpenTerminal(id);
        var main = new BacklogMain(_time);
        _backlog = new BacklogService(new BacklogStore(null), _time, maxRunning: 3, plansFirst: true)
        {
            NudgeOnChange = false,
            InstanceId = "statewalk",
            ProjectRoot = _ => Checkout,
            AgentFolders = () => [Checkout], // so that the item gets a worktree
            Worktrees = new GitBacklogWorktrees(),
            Main = main,
            Branches = new BranchLedger(main, new BranchDrops(Path.Combine(_root, "drops"), _time), _time)
            {
                FoldersOf = _ => [Checkout], RequestsOf = (_, _) => Task.FromResult<GitHubWork?>(_requests),
            },
            // Only the first item has a terminal; the agents of the others are at work all the time.
            IsLive = pid => !IsItsTerminal(pid) || _processes.RunsOrEndIsUntold(pid),
            FactsOf = pid => !IsItsTerminal(pid) ? new BacklogAgentFacts("working", OwnWord: true) : _processes.BacklogFactsOf(pid) is { } f ? f with { OpenQuestion = _processes.HasOpenQuestion(pid) } : null,
            CloseFactsOf = _processes.CloseFactsOf,
            CloseTerminal = _processes.CloseFinishedAsync,
            AskAgent = (_, _, _) => { _reminders++; return Task.FromResult(true); },
            Start = (item, _, _, _) =>
            {
                if (item.Reopened) OpenTerminal(item.ProcessId!);
                return Task.FromResult(BacklogStartResult.Started(item.Title != "work" ? "p-" + item.Id : item.Reopened ? item.ProcessId! : id));
            },
        };
    }

    private static string WordOf(BacklogItem item) => BacklogClosingWord.IsGiven(item) ? "Given" : item.Silence switch
    {
        null => "None",
        { Step: BacklogSilenceStep.Unclosed } => "Unclosed",
        { Reminders: 1 } => "Reminded",
        _ => "Twice",
    };

    private bool IsItsTerminal(string pid) => _terms.Any(t => t.Model.Id == pid);

    /// <summary>The first item's terminal: one at its start, and another each time it is reopened.</summary>
    private void OpenTerminal(string id)
    {
        _pty = new FeedPty(pid: 1);
        _term = new ManagedProcess(new ProcessModel
        {
            Id = id, SessionManagerId = "sm-statewalk", Kind = ProcessKind.Pty, Command = "claude", Name = "claude",
            StartedAt = DateTime.UtcNow, Cols = 100, Rows = 30,
        }, _pty, onExited: (_, pid, _) => _backlog.OnExited(pid, 129), hasScreen: true)
        { ProcessTable = () => [new(1, 0, "claude", [], CpuTicks: 0)], StatusClock = _time };
        _terms.Add(_term);
        _term.AttachAndStartReading(null);
        _processes.SeedProcessForTest(_term);
        _token = ProcessTokens.Issue(id);
    }

    public async Task<Reply?> StartAsync()
    {
        await GitAsync(Checkout, "init", "-q", "-b", "main");
        await GitAsync(Checkout, "commit", "-q", "--allow-empty", "-m", "first");
        if (await HookAsync("UserPromptSubmit", ActivityClassifier.Working) is { } refused) return Reply.Fault($"the fixture's prompt was refused: {refused.Code}");
        var head = (await RepositoryGit.CommitAsync(Checkout, "HEAD", CancellationToken.None)).Sha!;
        _item = Add("work", head, "work");
        _beside = Add("beside", head, "diag");
        _next = Add("next", head, "next", _item);
        _backlog.SetHeld(_next, true); // the closing word frees the files at once: when that lets the next one start is a step of its own here
        await LookAsync();
        if (Item is not { State: BacklogStates.Running, Worktree: not null }) return Reply.Fault("the fixture's item did not start in a worktree");
        if (_backlog.Store.Get(_beside) is not { State: BacklogStates.Running, Worktree: not null }) return Reply.Fault("the item beside it did not start in a worktree");
        _backlog.Runs(_term.Model.Id, Conversation);
        return null;
    }

    /// <summary>An item with a plan: only of one that has a plan does the daemon follow what of its work is on main while its agent rests.</summary>
    private string Add(string title, string head, string touches, params string[] needs)
    {
        var id = _backlog.Add(new BacklogService.AddRequest(Project, "app", BacklogAgents.Claude, "do it", title, null, BacklogPriority.Normal, null, null, null)).Item!.Id;
        var now = _time.GetUtcNow().UtcDateTime;
        var plan = new WorkPlan { Revision = 0, Summary = "x", Touches = [touches], DependsOn = needs, CheckedCommit = head, CheckedAt = now, WrittenBy = "agent", WrittenAt = now };
        return _backlog.SetPlan(id, plan, 0).Problem is { } problem ? throw new InvalidOperationException($"the plan of {title} was not taken: {problem}") : id;
    }

    public void Dispose()
    {
        foreach (var term in _terms) ProcessTokens.Revoke(term.Model.Id);
        try { _backlog.CleanupsSettled().Wait(Waits.Bound); } catch (Exception) { }
        _backlog.Dispose();
        foreach (var term in _terms)
            try { term.Dispose(); } catch (Exception) { }
        try { Directory.Delete(_root, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        _time.Advance(TimeSpan.FromMilliseconds(10));
        Reply? refused = null;
        var tree = Item.Worktree!.Path;
        if (!_pty.Ended) _word = WordOf(Item);
        switch (r.Action)
        {
            case "prompt" or "promptUnsolved" or "goesOnItself":
                var byUser = r.Action != "goesOnItself";
                if (byUser || _keeps is "NeedsInput" or "Reopened") _term.WriteInput(Convert.ToBase64String("go on\r"u8), fromUser: byUser);
                if (byUser && (_keeps is "NeedsInput" or "Reopened" or "Typing")) _keeps = "Nothing";
                if (byUser) _reminders = 0;
                refused = await HookAsync("UserPromptSubmit", ActivityClassifier.Working);
                break;
            case "needsInput":
                refused = await ReportAsync(new JsonObject { ["state"] = ActivityClassifier.NeedsInput, ["evidence"] = "type /login here" })
                    ?? await HookAsync("PostToolUse", ActivityClassifier.Working);
                _keeps = "NeedsInput";
                break;
            case "reopen":
                if (await _backlog.ReopenAsync(_item, CancellationToken.None) is not { Outcome: BacklogService.Outcome.Done } and var (outcome, _, why))
                    return Reply.Fault($"it was not reopened: {outcome}, {why}");
                if (!Directory.Exists(tree) || Item.Worktree!.Path != tree) return Reply.Fault("it was reopened, and not in the folder it had");
                refused = await HookAsync("SessionStart", ActivityClassifier.Idle);
                (_keeps, _reminders) = ("Reopened", 0);
                break;
            case "handIn":
                if (_backlog.SetLanding(_item, BacklogLanding.Landed, _term.Model.Id) != BacklogService.Outcome.Done) return Reply.Fault("its word was not taken");
                _reminders = 0;
                break;
            case "stopDone": refused = await HookAsync("Stop", ActivityClassifier.Idle, Account()); break;
            case "stopBehind":
                refused = await HookAsync("Stop", ActivityClassifier.Idle, Account(new JsonObject { ["id"] = "b1", ["type"] = "shell", ["status"] = "running", ["description"] = "suite" }));
                break;
            case "refuse": refused = await HookAsync("PermissionDenied", ActivityClassifier.Working); break;
            case "commit":
                await File.WriteAllTextAsync(Path.Combine(tree, $"work{++_files}.txt"), "work\n");
                await GitAsync(tree, "add", "-A");
                await GitAsync(tree, "commit", "-q", "-m", "work");
                _time.Advance(BacklogService.WorkLookEvery);
                await _backlog.WatchAsync(CancellationToken.None); // as its timer does, while the agent works
                _work = "Commit";
                break;
            case "leaveFile":
                await File.WriteAllTextAsync(Path.Combine(tree, "left.txt"), "left\n");
                _work = "File";
                break;
            case "openRequest":
                _requests = new GitHubWork(GitHubWorkStates.Ok, PullRequestsTotal: 1)
                {
                    PullRequests = [new GitHubPullRequest(7, "work", "https://example.com/7", null, true, 0, _time.GetUtcNow().ToUnixTimeMilliseconds(), Item.Worktree.Branch, "", false,
                        "yes", null, [], new GitHubChecks("passed", 1, 0, 0, 0, 0, [], []), null, [])],
                };
                _work = "Request";
                break;
            case "settled":
                if (_work == "Commit") await GitAsync(Checkout, "merge", "-q", "--ff-only", Item.Worktree.Branch);
                File.Delete(Path.Combine(tree, "left.txt"));
                _requests = new GitHubWork(GitHubWorkStates.Ok);
                _work = _work == "Commit" ? "Merged" : "OnMain";
                break;
            case "branchBeside":
                var other = _backlog.Store.Get(_beside)!.Worktree!;
                var folder = Path.Combine(_root, "elsewhere", "diag");
                await GitAsync(other.Path, "worktree", "add", "-q", "-b", other.Branch + "-diag2", folder);
                await File.WriteAllTextAsync(Path.Combine(folder, "diag.txt"), "diag\n");
                await GitAsync(folder, "add", "-A");
                await GitAsync(folder, "commit", "-q", "-m", "diag");
                _branchBeside = true;
                break;
            case "ask": _keeps = "Question"; break;
            case "message": _keeps = "Mail"; break;
            case "type":
                _term.Draft.ObserveUser("w"u8);
                _keeps = "Typing";
                break;
            case "open":
                if (!_term.TryClaim(_window.Client, 100, 30)) return Reply.Fault("the terminal was not the window's to have");
                _keeps = "Window";
                break;
            case "stayOpen":
                if (_backlog.StayOpen(_item, TimeSpan.FromHours(1)) != BacklogService.Outcome.Done) return Reply.Fault("the word to stay open was not taken");
                _keeps = "Stay";
                break;
            case "giveUp":
                _backlog.SetLanding(_item, BacklogLanding.GivenUp, _term.Model.Id);
                (_keeps, _reminders) = ("Unsolved", 0);
                break;
            case "over":
                if (_keeps == "Typing") _term.Draft.ObserveUser([0x15]);
                if (_keeps == "Window" && !_term.DetachIf(_window.Client)) return Reply.Fault("the window did not hold the terminal");
                _keeps = "Nothing";
                break;
            case "nextStarts":
                // The daemon does this beside the look at what may close, on a timer of its own.
                await _backlog.TickAsync(CancellationToken.None);
                _time.Advance(TimeSpan.FromMinutes(2));
                await _backlog.TickAsync(CancellationToken.None);
                await _backlog.WatchAsync(CancellationToken.None);
                _backlog.SetHeld(_next, false);
                await _backlog.TickAsync(CancellationToken.None);
                return Reply.Done();
            case "minutesPassClosed" or "minutesPassOpen" or "minutesPassSilent" or "minutesPassReminded" or "minutesPassUnclosed": await PassAsync(TimeSpan.FromMinutes(5)); break;
            case "stayPasses": await PassAsync(TimeSpan.FromHours(1)); break;
            default: return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
        }
        if (refused is not null) return refused;
        // After these nothing may be left that keeps it open or from being reminded, and in the model that happens as time passes: the next look is that one's.
        _looked = r.Action is not ("over" or "branchBeside" or "settled" or "open");
        if (_looked) await LookAsync();
        else await _backlog.TickAsync(CancellationToken.None);
        if (_keeps == "Stay" && !(Item.StayOpen is { } stay && stay.Until > _time.GetUtcNow().UtcDateTime)) _keeps = "Nothing";
        // The end of a program is told once its output has been read.
        if (_pty.Ended && !await Waits.UntilAsync(() => Item.State == BacklogStates.Finished)) return Reply.Fault("its program was ended, and its item goes on");
        if (_pty.Ended) await _backlog.CleanupsSettled();
        return Reply.Done();
    }

    private async Task LookAsync()
    {
        await _backlog.TickAsync(CancellationToken.None);
        await _backlog.CloseFinishedAsync(CancellationToken.None);
    }

    private async Task PassAsync(TimeSpan time)
    {
        var step = TimeSpan.FromSeconds(30);
        for (var passed = TimeSpan.Zero; passed < time && !_pty.Ended; passed += step)
        {
            _time.Advance(step);
            await LookAsync();
        }
    }

    private static JsonObject Account(params JsonNode[] tasks) => new() { ["tasks"] = new JsonArray(tasks), ["wakeups"] = 0, ["said"] = Said };

    private Task<Reply?> HookAsync(string hook, string state, JsonObject? background = null)
    {
        var args = new JsonObject
        {
            ["hook"] = ClaudeHookScope.Agent, ["event"] = hook,
            ["state"] = state, ["lifecycle"] = "hook:" + hook, ["at"] = _time.GetUtcNow().ToUnixTimeMilliseconds(),
        };
        if (background is not null) args["background"] = background;
        return ReportAsync(args);
    }

    private async Task<Reply?> ReportAsync(JsonObject args)
    {
        (args["processId"], args["callerToken"]) = (_term.Model.Id, _token);
        return Rpc.Refusal(await Rpc.CallAsync(_processes, _self, "process.reportActivity", args));
    }

    private static async Task GitAsync(string dir, params string[] args)
    {
        var r = await RepositoryGit.RunAsync(dir, ["-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", .. args], CancellationToken.None);
        if (r.ExitCode != 0) throw new InvalidOperationException($"git {string.Join(' ', args)}: {r.Stderr}");
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(Observe(machine));

    private Reply Observe(string machine)
    {
        var item = Item;
        if (_pty.Ended)
        {
            if (item is not { State: BacklogStates.Finished, Close.Step: BacklogCloseStep.Closed, LastMessage: Said, Conversation: Conversation })
                return Reply.Fault($"closed, and its item is {item.State}, done {item.Succeeded}, {item.Close?.Step}, “{item.LastMessage}”");
        }
        else if (item is not { State: BacklogStates.Running }) return Reply.Fault("the item ended, and its terminal goes on");
        // What it says keeps it open is what does.
        var says = _looked && item.Close is { Step: BacklogCloseStep.KeptOpen, Keeps.By: var by } ? by.ToString() : null;
        return machine switch
        {
            "Session" => Reply.Ok(_pty.Ended ? "Closed" : "Open"),
            "Turn" => _pty.Ended ? Reply.Ok("Done") : _backlog.SlotOf(item)?.Kind switch
            {
                null => Reply.Ok("Working"),
                // A question, too, is read off the slot: its turn is over behind it.
                BacklogSlotKind.Waiting when _processes.BacklogFactsOf(_term.Model.Id) is { Activity: "ready" } => Reply.Ok("Done"),
                BacklogSlotKind.Waiting => Reply.Ok("Behind"),
                BacklogSlotKind.Done => Reply.Ok("Done"),
                _ => Reply.Fault("nobody can tell whether its agent is finished"),
            },
            "Work" => says is "Work" or "Request" && (says == "Request") != (_work == "Request") || says is "Work" && _work is "OnMain" or "Merged"
                ? Reply.Fault($"kept open for {says}, with its work {_work}") : Reply.Ok(_work),
            "Keeps" => says is "Mail" or "Typing" or "Window" or "Stay" or "NeedsInput" or "Unsolved" && says != (_keeps == "Reopened" ? "Stay" : _keeps)
                ? Reply.Fault($"kept open for {says}, not for {_keeps}")
                : Reply.Ok(_keeps),
            "Word" => item switch
            {
                { State: BacklogStates.Finished } when item.Succeeded == item.IsUnclosed => Reply.Fault($"done {item.Succeeded}, and without closing {item.IsUnclosed}"),
                { State: BacklogStates.Finished } when item.Succeeded != (_word == "Given" || _work == "Merged") => Reply.Fault($"done {item.Succeeded}, with the word {_word} and its work {_work}"),
                { State: BacklogStates.Finished, IsUnclosed: false } => Reply.Ok(_word),
                { Silence: { } silence } when silence.Reminders != _reminders => Reply.Fault($"{silence.Reminders} reminders on record, {_reminders} sent"),
                _ => Reply.Ok(WordOf(item)),
            },
            "Refusal" => Reply.Ok(BacklogClosingWord.IsStepLeft(item) ? "Stands" : "None"),
            "Beside" => _backlog.Store.Get(_beside) is { State: BacklogStates.Running } ? Reply.Ok(_branchBeside ? "Branch" : "Nothing") : Reply.Fault("the item beside it ended"),
            "Next" => _backlog.Store.Get(_next)!.State switch
            {
                BacklogStates.Running => Reply.Ok("Started"),
                BacklogStates.Entered => Reply.Ok("Waits"),
                var state => Reply.Fault($"the item that waits for it is {state}"),
            },
            _ => Reply.Unsupported($"no observation for {machine}"),
        };
    }
}
