using BeagleTerm.Lifetimes;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Branches;
using BeagleTerm.SessionServer.Lifetimes;
using BeagleTerm.Utilities;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/lifetime-record.kdl over the real store, keeper and worktree maker, in a real repository, on a test clock.
///
/// Bindings: make, makeOnAFullDisk = <see cref="GitBacklogWorktrees.CreateAsync"/>, for the full disk with a store that cannot write;
/// makeCutShort = <see cref="WorktreeCreation"/> whose git never runs; cleanUp, cleanUpMeanwhile = <see cref="GitBacklogWorktrees.CleanupAsync"/>;
/// the sweeps = <see cref="LifetimeKeeper.SweepAsync"/> after longer than a creation takes; opens, ends = the terminal's record as a spawn
/// writes it and an end removes it.
/// Observed: the folder, and the records on the disk.
/// </summary>
sealed class LifetimeRecordDriver : IScenarioDriver
{
    public const string Fixture = "a-worktree-and-a-terminal-in-it";
    private const string ItemId = "bl_0123456789", Terminal = "t1";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "sw-lifetime-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly LifetimeStore _store;
    private readonly GitBacklogWorktrees _worktrees, _onAFullDisk;
    private readonly LifetimeKeeper _keeper;
    private BacklogWorktree? _made;
    private bool _runs;

    public LifetimeRecordDriver()
    {
        Directory.CreateDirectory(_root);
        _store = new LifetimeStore(Path.Combine(_root, "records"), _time);
        _keeper = new LifetimeKeeper(_store, _time) { TerminalRuns = _ => _runs };
        _worktrees = new GitBacklogWorktrees { Lifetimes = _keeper };
        var file = Path.Combine(_root, "full");
        File.WriteAllText(file, "");
        _onAFullDisk = new GitBacklogWorktrees { Lifetimes = new LifetimeKeeper(new LifetimeStore(file, _time), _time) };
    }

    private string Checkout => Path.Combine(_root, "app");
    /// <summary>Where the item's worktree is made, and what it is called.</summary>
    private string Tree => Path.Combine(_root, ".worktrees", "app-bl-0123456789");
    private const string Branch = "bl/0123456789";

    public async Task<Reply?> StartAsync()
    {
        Directory.CreateDirectory(Checkout);
        await Git("init", "-q", "-b", "main");
        await Git("-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", "commit", "-q", "--allow-empty", "-m", "first");
        return null;
    }

    private async Task Git(params string[] args)
    {
        var r = await RepositoryGit.RunAsync(Checkout, args, CancellationToken.None);
        if (r.ExitCode != 0) throw new InvalidOperationException($"git {args[0]}: {r.Stderr}");
    }

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(_root, recursive: true);
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "make":
                _made = await _worktrees.CreateAsync(Checkout, ItemId, CancellationToken.None);
                return _made is null ? Reply.Fault("no worktree was made") : Reply.Done();
            case "makeCutShort":
                try
                {
                    await new WorktreeCreation(Checkout, Branch, LifetimeOwner.Item(ItemId), LifetimeEnd.Merged) { Path = Tree }
                        .MakeAsync<bool>(_store, (_, _, _) => throw new OperationCanceledException(), made => made, CancellationToken.None);
                }
                catch (OperationCanceledException) { return Reply.Done(); }
                return Reply.Fault("the creation was not cut short");
            case "makeOnAFullDisk":
                try { await _onAFullDisk.CreateAsync(Checkout, ItemId, CancellationToken.None); }
                catch (BacklogWorktreeNotRecordedException) { return Reply.Done(); }
                return Reply.Fault("it was made, though nothing could be recorded");
            case "cleanUp" or "cleanUpMeanwhile":
                await _worktrees.CleanupAsync(_made!, CancellationToken.None);
                return Reply.Done();
            case "sweeps" or "sweepsTheStale":
                _time.Advance(LifetimeKeeper.Making + TimeSpan.FromMinutes(1));
                await _keeper.SweepAsync(CancellationToken.None);
                return Reply.Done();
            case "opens":
                _store.Write(Thing.Terminal(Terminal), LifetimeOwner.Item(ItemId), LifetimeEnd.WithOwner, needs: [_store.WorktreeHolding(Tree)!]);
                _runs = true;
                return Reply.Done();
            case "ends":
                _runs = false;
                _store.Forget(Thing.Terminal(Terminal));
                return Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(machine switch
    {
        "Worktree" => Reply.Ok(Directory.Exists(Tree) ? "Present" : "Absent"),
        "Record" => Reply.Ok(_store.Get(Thing.Worktree(Tree)) is null ? "None" : "Written"),
        "Terminal" => Reply.Ok(_store.Get(Thing.Terminal(Terminal)) is null ? "Closed" : "Running"),
        _ => Reply.Unsupported($"no observation for {machine}"),
    });
}
