using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;
using Git = BeagleTerm.Capabilities.GitCapabilityMethods;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Every method the daemon serves says, by name, which resource its requests are ordered by.
///
/// <para>
/// The ordering defects this daemon has had were one class, found one method at a time: a method
/// that fell through a prefix rule onto the wrong chain — <c>process.spawn</c> onto one chain for
/// every desktop, <c>db.connect</c> onto a chain per stray id, <c>file.write</c> unordered,
/// <c>filetree.watch</c> racing its unwatch, <c>sm.connect</c> and <c>sm.stop</c> for one desktop
/// on two unrelated chains, <c>ps.*</c> and <c>sm.*</c> for one runspace on two. A new method now
/// fails here until it has a policy, which forces the question to be asked when it is cheap.
/// </para>
/// </summary>
public sealed class DispatchOrderingPolicyTests
{
    [Fact]
    public void ClearAndIgnoreOfOneTerminal_HappenInTheOrderPressed_NeverBehindItsInput()
    {
        static string? Key(string method, object p) => DispatchOrdering.KeyFor(
            JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(1, method, p))!, authenticated: true);

        var ignore = Key("process.setAttention", new { processId = "p1", ignored = true });
        Assert.NotNull(ignore);
        Assert.Equal(ignore, Key("process.setAttention", new { processId = "p1", ignored = false }));
        Assert.NotEqual(ignore, Key("process.setAttention", new { processId = "p2", ignored = true }));
        Assert.NotEqual(ignore, Key("process.input", new { processId = "p1" }));
    }

    [Fact]
    public void AStopOfANamedCommand_IsOnNoChain_AndOneOfWhateverRunsKeepsItsPlace()
    {
        static string? Key(string method, object p) => DispatchOrdering.KeyFor(
            JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(1, method, p))!, authenticated: true);

        Assert.Null(Key("sm.cancel", new { sessionId = "s1", executionId = "e1" }));
        Assert.NotNull(Key("sm.cancel", new { sessionId = "s1" }));
        Assert.Equal(Key("sm.execRouted", new { sessionId = "s1" }), Key("sm.cancel", new { sessionId = "s1" }));
    }

    [Fact]
    public void AnAnswerToAPlanThatAsks_KeepsItsPlaceAmongWhatChangesThePlan()
    {
        static string? Key(string method) => DispatchOrdering.KeyFor(
            JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(1, method, new { id = "sd-1" }))!, authenticated: true);

        var answer = Key("server.replaceWithoutText");
        Assert.NotNull(answer);
        Assert.All(["server.announceShutdown", "server.cancelShutdown", "server.upgrade"], (string m) => Assert.Equal(answer, Key(m)));
        Assert.Null(Key("server.shutdownStatus")); // the window that waits asks on meanwhile
    }

    [Fact]
    public void AFetchOrPush_HoldsUpNoCommit_AndCanBeCancelled_AndAPullNeither()
    {
        static string? Key(string method, string cwd = "/work/x") => DispatchOrdering.KeyFor(
            JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(1, method, new { cwd }))!, authenticated: true);

        Assert.NotNull(Key(Git.Fetch));
        Assert.Equal(Key(Git.Fetch), Key(Git.Push));
        Assert.NotEqual(Key(Git.Fetch), Key(Git.Fetch, "/work/y"));
        Assert.NotEqual(Key(Git.Fetch), Key(Git.Commit));
        Assert.Equal(Key(Git.Commit), Key(Git.Pull));
        Assert.True(DispatchOrdering.IsCancellable(Git.Fetch) && DispatchOrdering.IsCancellable(Git.Push));
        Assert.False(DispatchOrdering.IsCancellable(Git.Pull) || DispatchOrdering.IsCancellable(Git.Commit));
    }

    [Fact]
    public async Task EveryRegisteredMethodHasAnExplicitOrderingPolicy()
    {
        var server = IsolatedDaemon.Create();
        try
        {
            // This process is on no test instance, whose daemons serve one method more (SmRpcHandler.ResetForTests.cs).
            var registered = server.RegisteredMethods().Append(SmRpcHandler.ResetForTestsMethod).ToHashSet(StringComparer.Ordinal);
            Assert.NotEmpty(registered);

            var missing = registered.Where(m => !DispatchOrdering.HasPolicy(m)).Order().ToArray();
            Assert.True(missing.Length == 0,
                "methods with no ordering policy in DispatchOrdering (say which resource each " +
                "touches — a stream key, a per-key chain, or Unordered): " + string.Join(", ", missing));

            // And no policy for a method nobody serves: a stale entry reads as coverage it is not.
            var stale = DispatchOrdering.PolicyMethods.Where(m => !registered.Contains(m)).Order().ToArray();
            Assert.True(stale.Length == 0,
                "ordering policies for methods no handler registers: " + string.Join(", ", stale));
        }
        finally
        {
            await server.DisposeAsync();
        }
    }
}
