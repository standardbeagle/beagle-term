using System.Text.Json;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Shutdown;

/// <summary>
/// <c>savedScreens.get</c> and <c>savedScreens.set {on}</c>: the switch of <see cref="RestartScreens"/> (Settings > Privacy).
/// A window that tells a host what the user chose on another computer adds when that was, <c>at</c>. Every client hears
/// <c>savedScreens.changed</c>, so that each window tells the hosts it is connected to.
/// It is the user's: a terminal, or a connection that ever presented a terminal's token, may read it and not change it.
/// </summary>
internal sealed class SavedScreensRpcHandler : RpcHandlerBase
{
    internal const string GetMethod = "savedScreens.get";
    internal const string SetMethod = "savedScreens.set";
    internal const string ChangedNotification = "savedScreens.changed";
    private readonly Func<RestartScreens> _screens;
    private readonly Func<Task> _changed;

    /// <param name="changed">Tells every client.</param>
    public SavedScreensRpcHandler(Func<RestartScreens> screens, Func<Task> changed)
    {
        _screens = screens;
        _changed = changed;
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
        long? chosenAt = null;
        if (request.GetParam("at") is { } at)
        {
            if (at.ValueKind != JsonValueKind.Number || !at.TryGetInt64(out var ms) || ms <= 0)
            {
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "at is a time in milliseconds", new { reason = "bad-request" }, ct);
                return;
            }
            chosenAt = ms;
        }
        var before = _screens().Choice;
        var kept = _screens().Set(on.GetBoolean(), chosenAt);
        await client.ReplyAsync(request, Wire(kept), ct);
        if (_screens().Choice != before) await _changed().ConfigureAwait(false);
    }

    private object Wire(bool kept)
    {
        var state = _screens().State;
        var choice = _screens().Choice;
        return new
        {
            supported = state.Supported, on = state.On, why = state.Why, untilRestart = state.UntilRestart, kept,
            choice = choice is null ? null : new { on = choice.On, at = choice.At },
        };
    }
}
