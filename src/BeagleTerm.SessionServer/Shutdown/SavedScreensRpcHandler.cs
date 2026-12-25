using System.Text.Json;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Shutdown;

/// <summary>
/// <c>savedScreens.get</c> and <c>savedScreens.set {on}</c>: the switch of <see cref="RestartScreens"/> (Settings > Privacy).
/// It is the user's: a terminal, or a connection that ever presented a terminal's token, may read it and not change it.
/// </summary>
internal sealed class SavedScreensRpcHandler : RpcHandlerBase
{
    internal const string GetMethod = "savedScreens.get";
    internal const string SetMethod = "savedScreens.set";
    private readonly Func<RestartScreens> _screens;

    public SavedScreensRpcHandler(Func<RestartScreens> screens)
    {
        _screens = screens;
        Register("savedScreens.get", RpcWork.Plumbing, HandleGetAsync);
        Register("savedScreens.set", RpcWork.Plumbing, HandleSetAsync);
    }

    private Task HandleGetAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct) => client.ReplyAsync(request, Wire(kept: true), ct);

    private async Task HandleSetAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (CallerIdentity.Of(client, request).ProcessId is not null || client.IsProcessCaller)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "A terminal cannot change what is saved of terminals: it is the user's setting",
                new { reason = "terminal-refused" }, ct);
            return;
        }
        if (request.GetParam("on") is not { ValueKind: JsonValueKind.True or JsonValueKind.False } on)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "on is true or false", new { reason = "bad-request" }, ct);
            return;
        }
        await client.ReplyAsync(request, Wire(_screens().Set(on.GetBoolean())), ct);
    }

    private object Wire(bool kept)
    {
        var state = _screens().State;
        return new { supported = state.Supported, on = state.On, why = state.Why, untilRestart = state.UntilRestart, kept };
    }
}
