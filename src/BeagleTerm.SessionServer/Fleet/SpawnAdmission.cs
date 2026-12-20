using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Fleet;

/// <summary>
/// Whether an agent terminal waits for its agent slot (docs/features/fleet-allocation.md, "Enforcement"). The
/// daemon decides, from who is asking — never from a claim in the request.
/// <list type="bullet">
/// <item><b>The user</b> — the window's own connection, with no terminal's token, acting for nobody
/// (<c>onBehalfOf</c>): a command typed in a tab, a new tile, a Restart or Resume the user pressed. A launcher's spawn
/// (<c>launch</c>: a template, a Checks rerun, op start) is the user's only when the window says the user clicked it
/// (<c>byUser: true</c>, <see cref="ByUserParam"/>), which the window sets on a click and the daemon never sets on a
/// launch of its own (a backlog drain, an operation re-run after a replace). It starts at once. Its slot is booked all the same, so the queue counts it and the work agents launch
/// waits behind it; the host may go over its cap while it runs.</item>
/// <item><b>Anything else</b> — a terminal's <c>bctl</c> or MCP call (its token proves which terminal), a relay through
/// the window for one, a launcher. It waits for its slot, as before.</item>
/// </list>
/// A caller cannot buy the user's rule: a token marks its connection as a terminal's, which is then never a window
/// (<see cref="CallerIdentity.Of"/>), and a token that proves nothing still counts as a terminal asking.
/// </summary>
internal static class SpawnAdmission
{
    internal enum Rule { Waits, StartsAtOnce }

    /// <summary>The window's word that the user clicked this launch (a template, a rerun). Only a window's counts.</summary>
    internal const string ByUserParam = "byUser";

    public static Rule Decide(Caller caller, JsonRpcRequest request) =>
        caller.IsWindow
        && caller.ProcessId is null
        && request.GetStringParam(ProcessTokens.Param) is null
        && request.GetParam("onBehalfOf") is null
        && (request.GetStringParam("launch") is null || request.GetParam(ByUserParam) is { ValueKind: System.Text.Json.JsonValueKind.True })
            ? Rule.StartsAtOnce
            : Rule.Waits;
}
