using System.Text.Json;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Shutdown;

/// <summary>
/// <c>savedScreens.get</c> and <c>savedScreens.set {on}</c>: the switch of <see cref="RestartScreens"/> (Settings > Privacy).
/// A window that tells a host what the user chose on another computer names that choice: <c>by</c>, <c>at</c> and its <c>age</c>
/// (<see cref="SavedScreensChoice"/>). Every client hears <c>savedScreens.changed</c>, so that each window tells its hosts.
/// It is the user's: a terminal, or a connection that ever presented a terminal's token, may read it and not change it.
/// </summary>
internal sealed class SavedScreensRpcHandler : RpcHandlerBase
{
    internal const string GetMethod = "savedScreens.get";
    internal const string SetMethod = "savedScreens.set";
    internal const string ChangedNotification = "savedScreens.changed";
    private readonly Func<RestartScreens> _screens;
    private readonly Func<Task> _changed;

    /// <param name="changed">Tells every client, if the choice is another one now.</param>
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
        SavedScreensChoice? told = null;
        long? age = null;
        if (request.GetParam("by") is { } by)
        {
            if (by.ValueKind != JsonValueKind.String || by.GetString() is not { Length: > 0 and <= MaxByChars } name || Milliseconds(request.GetParam("at")) is not { } at
                || request.GetParam("age") is { ValueKind: not JsonValueKind.Null } given && (age = Milliseconds(given)) is null)
            {
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "by is a name, at and age are milliseconds", new { reason = "bad-request" }, ct);
                return;
            }
            told = new(on.GetBoolean(), name, at);
        }
        await client.ReplyAsync(request, Wire(told is null ? _screens().Set(on.GetBoolean()) : _screens().Take(told, age)), ct);
        await _changed().ConfigureAwait(false);
    }

    private const int MaxByChars = 80;

    private static long? Milliseconds(JsonElement? value) =>
        value is { ValueKind: JsonValueKind.Number } n && n.TryGetInt64(out var ms) && ms >= 0 ? ms : null;

    private object Wire(bool kept)
    {
        var state = _screens().State;
        var asked = _screens().Asked;
        return new
        {
            supported = state.Supported, on = state.On, why = state.Why, untilRestart = state.UntilRestart, kept,
            choice = asked.Choice is { } c ? new { on = c.On, by = c.By, at = c.At, age = asked.Age } : null,
            unreadable = asked.Unreadable,
        };
    }
}
