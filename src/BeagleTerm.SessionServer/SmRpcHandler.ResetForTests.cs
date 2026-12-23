using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>
/// <c>sm.resetForTests</c>: ends every session manager of this daemon, with every terminal in it. Between two browser
/// tests only the window's own record says what is running, and it does not name everything: a terminal tile's session
/// is bound to no context there, and a terminal may be on no desktop at all.
///
/// <para>
/// It exists on a test instance's daemon only (<see cref="BeagleTermPaths.IsTestInstance"/>). On any other the method is
/// never registered, so no caller, with any argument, can end the terminals of the instance somebody works in.
/// </para>
///
/// <para>
/// The reset (<c>closeAllSessions</c>) first ends what the window names, then asks each daemon for this. Never widen the
/// rule for which instance is a test instance (<c>e2e</c>, its lanes, <c>ci</c>): it is what keeps a reset from ending the
/// terminals of <c>default</c> or <c>dev</c>.
/// </para>
/// </summary>
internal sealed partial class SmRpcHandler
{
    internal const string ResetForTestsMethod = "sm.resetForTests";

    private void RegisterResetForTests(string? instance)
    {
        if (BeagleTermPaths.IsTestInstance(instance ?? BeagleTermPaths.InstanceName))
            Register(ResetForTestsMethod, RpcWork.Plumbing, HandleSmResetForTests);
    }

    private async Task HandleSmResetForTests(ServerClient client, JsonRpcRequest request, CancellationToken cancellationToken)
    {
        // Through sm.stop's own body, so a manager another live client holds is that client's here as well.
        var ends = await Task.WhenAll(_registry.Managers.Keys.ToList().Select(async id =>
        {
            try
            {
                var result = await StopAsync(SmStopSelector.Manager(id), StopRequest.Naming([], all: true),
                    holder => OwnershipGuard.MayAct(holder, client, request), cancellationToken);
                return result.RefusedHolder is null ? End.Stopped : End.Kept;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                // The manager stays listed for the next reset; the others still end.
                ServerLog.Log($"{ResetForTestsMethod}: {id} would not end: {ex.GetType().Name}");
                return End.Failed;
            }
        }));
        await client.WriteResponseAsync(request.Id, new
        {
            stopped = ends.Count(e => e == End.Stopped),
            kept = ends.Count(e => e == End.Kept),
            failed = ends.Count(e => e == End.Failed)
        }, cancellationToken);
    }

    private enum End { Stopped, Kept, Failed }
}
