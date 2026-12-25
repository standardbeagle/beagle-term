using System.Text.Json;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.FirstTask;

/// <summary>
/// <c>firstTask.get {window, unanswered}</c> → <c>{happened, mayAsk}</c>: whether the window may ask its question now
/// (<see cref="FirstTaskRecord.MayAsk"/>). <c>firstTask.note {window}</c>: a task the window was told of, here or
/// on another host, and this computer's daemon keeps the record. Windows on this computer only.
///
/// <para>
/// <c>firstTask.happened</c> goes to the window whose person started the task and to no other, once for each connection: the other
/// windows of a shared host are other people's, and a host whose own record is old still tells a computer that is new. That
/// window notes it with its own computer's daemon, which tells every window there to ask again (<c>firstTask.noted</c>).
/// </para>
/// </summary>
internal sealed class FirstTaskRpcHandler : RpcHandlerBase
{
    public const string Get = "firstTask.get";
    public const string NoteMethod = "firstTask.note";
    public const string Happened = "firstTask.happened";
    public const string Noted = "firstTask.noted";

    /// <summary>E2E only, never on the default instance: <c>forget: true</c> on <see cref="Get"/> starts over.</summary>
    internal const string E2eVariable = "BEAGLE_E2E_TELEMETRY_HOOK";

    private readonly Func<string, string, object, bool> _tellWindow;
    private readonly Action<string, object> _tellWindows;
    private readonly bool _mayForget;

    public FirstTaskRecord Record { get; }

    /// <param name="tellWindow">Tells one connection's window; false when it is not one that listens.</param>
    /// <param name="tellWindows">Tells every window on this computer.</param>
    public FirstTaskRpcHandler(FirstTaskRecord record, Func<string, string, object, bool> tellWindow, Action<string, object> tellWindows,
        bool? mayForget = null)
    {
        Record = record;
        _tellWindow = tellWindow;
        _tellWindows = tellWindows;
        _mayForget = mayForget ?? (!BeagleTermPaths.IsDefaultInstance && Environment.GetEnvironmentVariable(E2eVariable) == "1");
        Register(Get, RpcWork.Plumbing, HandleGetAsync);
        Register(NoteMethod, RpcWork.Plumbing, HandleNoteAsync);
    }

    /// <summary>
    /// What to call when the command <paramref name="request"/> starts has finished without an error, or the terminal it starts has
    /// ended; null when it is not the person's: an agent's, a launcher's, a relay's (<see cref="ProcessRpcHandler.StartedByThePerson"/>, the same rule that gives the person's own
    /// terminals their slot).
    /// </summary>
    public Action? WatchFor(ServerClient client, JsonRpcRequest request)
    {
        if (!client.IsLocalWindow || !ProcessRpcHandler.StartedByThePerson(client, request)) return null;
        return () =>
        {
            var first = !Record.Happened;
            Record.Note();
            // The first one here is told whatever this connection has heard before.
            if ((client.MarkFirstTaskTold() || first) && !_tellWindow(client.Id, Happened, new { })) client.FirstTaskNotTold();
        };
    }

    private async Task HandleGetAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (!await RequireWindowAsync(client, request, ct)) return;
        if (_mayForget && request.GetParam("forget") is { ValueKind: JsonValueKind.True }) Record.Forget();
        await client.ReplyAsync(request, new
        {
            happened = Record.Happened,
            mayAsk = Record.MayAsk(request.GetParam("unanswered") is { ValueKind: JsonValueKind.True }),
        }, ct);
    }

    private async Task HandleNoteAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (!await RequireWindowAsync(client, request, ct)) return;
        Record.Note();
        _tellWindows(Noted, new { });
        await client.ReplyAsync(request, new { happened = true }, ct);
    }

    private static async Task<bool> RequireWindowAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (client.TryDeclareWindow(request) && client.IsLocalWindow) return true;
        await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Only the BeagleTerm window can request this",
            new { reason = "not-window" }, ct);
        return false;
    }
}
