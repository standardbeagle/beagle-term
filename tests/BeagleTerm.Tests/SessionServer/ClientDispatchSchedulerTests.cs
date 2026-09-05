using System.Collections.Concurrent;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using Xunit;

// Namespace matches the folder's existing convention (ManagedProcessReattachTests et al):
// BeagleTerm.Tests.SessionServer would shadow the real BeagleTerm.SessionServer namespace for
// every other file in the assembly.
namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The daemon's read loop used to await each dispatch, so one slow handler blocked every later
/// request on the same connection — an agent turn waiting on a rate-limited API held up the
/// <c>sm.connect</c> for a new tab until the client's deadline killed it. These pin the two
/// halves of the fix that have to hold together: independent streams really do run
/// concurrently, and the streams that must stay ordered still do.
/// </summary>
public class ClientDispatchSchedulerTests
{
    private static ClientDispatchScheduler NewScheduler() => new(_ => { });

    private static JsonRpcRequest Request(string method, string? paramsJson = null)
        => JsonRpcProtocol.TryParseRequest(paramsJson is null
            ? $$"""{"jsonrpc":"2.0","id":1,"method":"{{method}}"}"""
            : $$"""{"jsonrpc":"2.0","id":1,"method":"{{method}}","params":{{paramsJson}}}""")!;

    [Fact]
    public async Task AStuckRequestDoesNotBlockAnUnrelatedOne()
    {
        // The reported failure, reduced: an agent turn that never returns must not stop a new
        // tab's connect from being served.
        var scheduler = NewScheduler();
        var stuck = new TaskCompletionSource();
        var unrelatedRan = new TaskCompletionSource();

        scheduler.Run("acp:session-a", () => stuck.Task);
        scheduler.Run(null, () => { unrelatedRan.TrySetResult(); return Task.CompletedTask; });

        var finished = await Task.WhenAny(unrelatedRan.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.True(finished == unrelatedRan.Task,
            "an unordered request must run while another stream is wedged");

        stuck.SetResult();
    }

    [Fact]
    public async Task RequestsOnOneStreamKeepTheirOrder()
    {
        // Keystrokes. Concurrency here would reorder what the user typed.
        var scheduler = NewScheduler();
        var order = new ConcurrentQueue<int>();
        var done = new TaskCompletionSource();

        for (var i = 0; i < 25; i++)
        {
            var n = i;
            scheduler.Run("process:pty-1", async () =>
            {
                // Yield so a scheduler that merely started tasks in order would still be caught:
                // the ordering has to survive an await, not just the dispatch call.
                await Task.Yield();
                order.Enqueue(n);
                if (n == 24) done.TrySetResult();
            });
        }

        await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(Enumerable.Range(0, 25), order);
    }

    [Fact]
    public async Task DifferentStreamsDoNotWaitForEachOther()
    {
        var scheduler = NewScheduler();
        var blockA = new TaskCompletionSource();
        var bRan = new TaskCompletionSource();

        scheduler.Run("process:pty-a", () => blockA.Task);
        scheduler.Run("process:pty-b", () => { bRan.TrySetResult(); return Task.CompletedTask; });

        var finished = await Task.WhenAny(bRan.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.True(finished == bRan.Task, "one PTY's backlog must not stall another PTY");

        blockA.SetResult();
    }

    [Fact]
    public async Task AFaultedRequestDoesNotStrandTheRestOfItsStream()
    {
        // A handler that throws must not leave the chain permanently broken — the next
        // keystroke on that PTY still has to be delivered.
        var scheduler = NewScheduler();
        var afterFault = new TaskCompletionSource();

        scheduler.Run("process:pty-1", () => throw new InvalidOperationException("boom"));
        scheduler.Run("process:pty-1", () => { afterFault.TrySetResult(); return Task.CompletedTask; });

        var finished = await Task.WhenAny(afterFault.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.True(finished == afterFault.Task, "a faulted request must not block its successors");
    }

    [Fact]
    public async Task DrainWaitsForInFlightWorkBeforeCleanup()
    {
        // Disconnect cleanup tears down session state; it must not do so underneath a handler
        // that is still writing to it.
        var scheduler = NewScheduler();
        var finished = false;

        scheduler.Run("process:pty-1", async () =>
        {
            await Task.Delay(150);
            finished = true;
        });

        await scheduler.DrainAsync(TimeSpan.FromSeconds(5));
        Assert.True(finished, "drain must not return while a request is still running");
    }

    [Fact]
    public async Task DrainIsBoundedSoAWedgedHandlerCannotBlockCleanupForever()
    {
        var scheduler = NewScheduler();
        var wedged = new TaskCompletionSource();
        scheduler.Run("acp:session-a", () => wedged.Task);

        var started = DateTime.UtcNow;
        await scheduler.DrainAsync(TimeSpan.FromMilliseconds(300));
        var elapsed = DateTime.UtcNow - started;

        Assert.True(elapsed < TimeSpan.FromSeconds(3), $"drain should give up promptly, took {elapsed}");
        wedged.SetResult();
    }

    // --- ordering keys -------------------------------------------------------------------

    [Fact]
    public void SessionScopedMethodsOrderPerSession()
    {
        var a = DispatchOrdering.KeyFor(Request("acp.input", """{"sessionId":"s1"}"""), true);
        var b = DispatchOrdering.KeyFor(Request("acp.input", """{"sessionId":"s1"}"""), true);
        var c = DispatchOrdering.KeyFor(Request("acp.input", """{"sessionId":"s2"}"""), true);

        Assert.Equal(a, b);
        Assert.NotEqual(a, c);
    }

    [Fact]
    public void ANewTabsConnectIsNotOnAnAgentsChain()
    {
        // The property the original hang was about: a new tab must not queue behind a stuck
        // agent turn. That comes from being a different FAMILY, not from being unordered —
        // sm.connect is still keyed, because its handler resolves a missing sessionId to the
        // client's default session and touches it.
        var connect = DispatchOrdering.KeyFor(Request("sm.connect", """{"connectionKind":"wsl"}"""), true);
        var agent = DispatchOrdering.KeyFor(Request("acp.input", """{"sessionId":"s1"}"""), true);

        Assert.NotEqual(connect, agent);
    }

    [Fact]
    public void OnlyStreamlessFamiliesAreUnordered()
    {
        // These own no session state, so ordering them buys nothing and costs latency.
        Assert.Null(DispatchOrdering.KeyFor(Request("health"), true));
        Assert.Null(DispatchOrdering.KeyFor(Request("file.read", """{"path":"/x"}"""), true));
        Assert.Null(DispatchOrdering.KeyFor(Request("git.status", """{"cwd":"/x"}"""), true));
    }

    [Fact]
    public void AMissingSessionIdMeansTheDefaultSession_NotNoSession()
    {
        // The regression this pins: ps.resolveCommand with no sessionId resolves to the client's
        // default session and USES ITS RUNSPACE. Treating the absent id as "unordered" let two
        // such calls run concurrently on one runspace, and PowerShell — which is not reentrant —
        // failed them as "ps.resolveCommand failed: Internal error".
        var a = DispatchOrdering.KeyFor(Request("ps.resolveCommand", """{"command":"git status"}"""), true);
        var b = DispatchOrdering.KeyFor(Request("ps.resolveCommand", """{"command":"ls"}"""), true);

        Assert.NotNull(a);
        Assert.Equal(a, b);
    }

    [Fact]
    public void TheDefaultSessionIsNotSharedWithAnExplicitlyNamedOne()
    {
        // Different sessions still proceed independently; only the unnamed ones collapse
        // together, because they are all the same default session.
        var byDefault = DispatchOrdering.KeyFor(Request("ps.getEnvironment"), true);
        var named = DispatchOrdering.KeyFor(Request("ps.getEnvironment", """{"sessionId":"s9"}"""), true);

        Assert.NotEqual(byDefault, named);
    }

    [Fact]
    public void ExecsOnOneSessionManagerStayOrdered()
    {
        // Two commands submitted in order must run in that order.
        var a = DispatchOrdering.KeyFor(Request("sm.exec", """{"sessionId":"sm1","command":"a"}"""), true);
        var b = DispatchOrdering.KeyFor(Request("sm.exec", """{"sessionId":"sm1","command":"b"}"""), true);
        Assert.NotNull(a);
        Assert.Equal(a, b);
    }

    [Fact]
    public void TheSameIdInDifferentIdSpacesDoesNotShareAChain()
    {
        // process.* and session.* are separate id-spaces; an id colliding across them must not
        // serialize two unrelated streams against each other.
        var process = DispatchOrdering.KeyFor(Request("process.input", """{"processId":"x"}"""), true);
        var session = DispatchOrdering.KeyFor(Request("session.input", """{"sessionId":"x"}"""), true);

        Assert.NotEqual(process, session);
    }

    [Fact]
    public void QueriesOnOneDatabaseConnectionStayOrdered()
    {
        // A SqliteConnection is not thread-safe. Two db.query calls on the same connectionId
        // used to run concurrently (db.* was unordered), and a timeout on one of them
        // sqlite3_interrupt-ed the other mid-statement.
        var a = DispatchOrdering.KeyFor(Request("db.query", """{"connectionId":"c1","sql":"select 1"}"""), true);
        var b = DispatchOrdering.KeyFor(Request("db.query", """{"connectionId":"c1","sql":"select 2"}"""), true);
        var other = DispatchOrdering.KeyFor(Request("db.query", """{"connectionId":"c2","sql":"select 1"}"""), true);

        Assert.NotNull(a);
        Assert.Equal(a, b);
        Assert.NotEqual(a, other);
    }

    [Fact]
    public void ADatabaseRequestWithoutAConnectionIdIsStillOrdered()
    {
        // db.connect names no connection yet; it falls onto the client's default db chain
        // instead of being unordered — the same "absent id is not no stream" rule as ps.*.
        var connect = DispatchOrdering.KeyFor(Request("db.connect", """{"path":"/x.db"}"""), true);
        var another = DispatchOrdering.KeyFor(Request("db.connect", """{"path":"/y.db"}"""), true);
        var named = DispatchOrdering.KeyFor(Request("db.query", """{"connectionId":"c1"}"""), true);

        Assert.NotNull(connect);
        Assert.Equal(connect, another);
        Assert.NotEqual(connect, named);
    }

    [Fact]
    public void ADatabaseConnectionDoesNotShareAChainWithASessionOfTheSameId()
    {
        // Different id-spaces: a db connection id colliding with a session id must not
        // serialize a query against a PowerShell exec.
        var db = DispatchOrdering.KeyFor(Request("db.query", """{"connectionId":"x"}"""), true);
        var sm = DispatchOrdering.KeyFor(Request("sm.exec", """{"sessionId":"x"}"""), true);

        Assert.NotEqual(db, sm);
    }

    [Fact]
    public void EverythingIsOrderedUntilTheClientIsAuthenticated()
    {
        // Auth is a state every later request reads; racing it would let a method be refused by
        // a check that was about to pass.
        var auth = DispatchOrdering.KeyFor(Request("auth"), false);
        var other = DispatchOrdering.KeyFor(Request("file.read", """{"path":"/x"}"""), false);

        Assert.NotNull(auth);
        Assert.Equal(auth, other);
    }
}
