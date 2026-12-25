using System.Text.Json;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.FirstTask;

/// <summary>
/// <c>firstTask.get {window, unanswered}</c> → <c>{happened, mayAsk}</c>: whether the window may ask its question now
/// (<see cref="FirstTaskRecord.MayAsk"/>). <c>firstTask.note {window}</c>: a task on another host the window is connected to
/// did it; that host's daemon told the window, and this one keeps the record. Windows on this computer only.
///
/// <para>
/// <c>firstTask.happened</c> goes to every such window when it happens here, and once for each connection whose person starts
/// something that comes to its end: a host whose own record is old still tells a computer that is new.
/// </para>
/// </summary>
internal sealed class FirstTaskRpcHandler : RpcHandlerBase
{
    public const string Get = "firstTask.get";
    public const string NoteMethod = "firstTask.note";
    public const string Happened = "firstTask.happened";

    /// <summary>E2E only, never on the default instance: <c>forget: true</c> on <see cref="Get"/> starts over.</summary>
    internal const string E2eVariable = "BEAGLE_E2E_TELEMETRY_HOOK";

    private readonly Action<string, object> _tellWindows;
    private readonly bool _mayForget;

    public FirstTaskRecord Record { get; }

    public FirstTaskRpcHandler(FirstTaskRecord record, Action<string, object> tellWindows, bool? mayForget = null)
    {
        Record = record;
        _tellWindows = tellWindows;
        _mayForget = mayForget ?? (!BeagleTermPaths.IsDefaultInstance && Environment.GetEnvironmentVariable(E2eVariable) == "1");
        Record.JustHappened = () => _tellWindows(Happened, new { });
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
            // The first one tells every window itself (JustHappened).
            if (client.MarkFirstTaskTold() && !first) _ = Task.Run(() => _tellWindows(Happened, new { }));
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
        await client.ReplyAsync(request, new { happened = true }, ct);
    }

    private static async Task<bool> RequireWindowAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (client.TryDeclareWindow(request) && client.IsLocalWindow) return true;
        await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Only the BeagleTerm window may ask this",
            new { reason = "not-window" }, ct);
        return false;
    }
}
