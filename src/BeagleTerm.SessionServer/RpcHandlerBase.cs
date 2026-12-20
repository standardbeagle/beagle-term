using System.Text.Json;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Interface for all RPC method group handlers (ps.*, session.*, sm.*, etc.).
/// </summary>
internal interface IRpcHandler
{
    Task HandleAsync(string method, ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken);
}

/// <summary>
/// Base class for RPC handlers that eliminates repeated switch dispatch,
/// MethodNotFound default handling, and parameter extraction helpers.
/// Concrete handlers register methods in their constructor via <see cref="Register"/>.
/// </summary>
internal abstract class RpcHandlerBase : IRpcHandler
{
    private readonly Dictionary<string, Func<ServerClient, JsonRpcRequest, CancellationToken, Task>> _methods = new();

    private readonly Dictionary<string, RpcWork> _work = new(StringComparer.Ordinal);

    /// <summary>
    /// Registers a handler for a specific RPC method name (e.g. "ps.execute"), saying whether it STARTS NEW WORK on this
    /// daemon (<see cref="RpcWork"/>) — required, so a method that creates a process, a session or an agent cannot be
    /// added without deciding what a draining daemon does with it (<see cref="DrainPolicy"/>).
    /// </summary>
    protected void Register(string method, RpcWork work, Func<ServerClient, JsonRpcRequest, CancellationToken, Task> handler)
    {
        _methods[method] = handler;
        _work[method] = work;
    }

    /// <summary>Every method this handler serves (the dispatch-ordering coverage test reads it).</summary>
    internal IEnumerable<string> RegisteredMethods => _methods.Keys;

    /// <summary>What each method this handler serves declared at its registration.</summary>
    internal IEnumerable<KeyValuePair<string, RpcWork>> RegisteredWork => _work;

    /// <summary>
    /// What a live upgrade does with <paramref name="request"/>, when this handler decides it itself; null: the table does
    /// (<see cref="LiveUpgrade.HandoverPolicy"/>).
    /// </summary>
    internal virtual LiveUpgrade.HandoverRule? HandoverRuleOf(JsonRpcRequest request) => null;

    private readonly HashSet<string> _features = new(StringComparer.Ordinal);

    /// <summary>
    /// Declares an option-level feature of a method this handler serves (<c>msg.send.whenReady</c>):
    /// something a client cannot learn from the method's name alone. Declared next to the
    /// <see cref="Register"/> call of the method that implements it, so the daemon's
    /// <c>server.capabilities</c> answer is what the code does, never a list kept beside it.
    /// </summary>
    protected void Feature(string name) => _features.Add(name);

    /// <summary>The features this handler declared (<see cref="Feature"/>).</summary>
    internal IEnumerable<string> RegisteredFeatures => _features;

    /// <inheritdoc />
    public async Task HandleAsync(string method, ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (_methods.TryGetValue(method, out var handler))
            await handler(client, request, cancellationToken);
        else
            await client.ReplyErrorAsync(request, JsonRpcProtocol.MethodNotFound,
                $"Method '{method}' not found", cancellationToken);
    }

    /// <summary>The text of every "session manager not found"; the frontend shows it as-is.</summary>
    internal const string SessionManagerNotFoundMessage = "Session manager not found";

    /// <summary>
    /// The daemon's one answer for a session manager it does not know. It always carries the id
    /// and this daemon's instance id: together they let the GUI tell "the daemon restarted under
    /// this page" (rebind and resend; nothing ran) from any other refusal without a second,
    /// non-atomic health round trip (<c>BridgeRefusals.IsSessionManagerGone</c>). A copy without
    /// the data reads as an ordinary refusal and the caller cannot recover.
    /// </summary>
    protected static Task ReplySessionManagerNotFoundAsync(ServerClient client, JsonRpcRequest request,
        string? sessionManagerId, CancellationToken cancellationToken)
        => client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, SessionManagerNotFoundMessage,
            new { sessionManagerId, daemonInstanceId = SessionServer.InstanceId }, cancellationToken);

    /// <summary>
    /// Extracts an integer parameter from the request, or null if not present or not a 32-bit
    /// integer. A JSON number that isn't a valid Int32 (fractional, out of range, exponent form)
    /// yields null rather than throwing — <see cref="JsonElement.GetInt32"/> would throw
    /// <see cref="FormatException"/>/<see cref="OverflowException"/>, which a client could use to
    /// tear down the connection (the dispatch loop has no per-request catch of its own).
    /// </summary>
    protected static int? GetIntParam(JsonRpcRequest request, string name)
    {
        var element = request.GetParam(name);
        if (element is not { } el) return null;
        return el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var value) ? value : null;
    }
}
