using BeagleTerm.Telemetry;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The daemon's share of usage statistics (docs/privacy/telemetry.md). The daemon never decides,
/// stores or sends anything: it counts in memory, from the schema's closed vocabulary, what only it
/// sees — that it started, that a remote window (the phone client) attached, and the signatures of
/// the errors its dispatcher caught — and hands the counts to the desktop window's backend, the one
/// process that sends, when that backend asks. Nothing is written to disk; a restart forgets them.
///
/// <para>
/// <c>telemetry.drain {window: true}</c> → the tally (exact counts, local only) and a reset. Only a
/// local window may drain: a terminal's agent or a phone cannot read or empty it.
/// </para>
/// </summary>
internal sealed class TelemetryRpcHandler : RpcHandlerBase
{
    public const string DrainMethod = "telemetry.drain";

    private readonly bool _available;

    public TelemetryTally Tally { get; } = new();

    /// <param name="available">Overrides <see cref="UsageStatistics.Available"/> in a test. While false nothing is counted.</param>
    public TelemetryRpcHandler(bool? available = null)
    {
        _available = available ?? UsageStatistics.Available;
        if (_available) Tally.Count("daemon.start");
        Register(DrainMethod, RpcWork.Plumbing, HandleDrainAsync);
    }

    /// <summary>Counts a remote window (the phone client), once per connection.</summary>
    public void NoteClient(ServerClient client)
    {
        if (!_available) return;
        if (client.IsWindow && client.WindowOrigin == WindowOrigin.Remote && client.MarkTelemetryCounted())
            Tally.Count("client.phone");
    }

    /// <summary>A request whose handler threw: its type and our frames, never its message.</summary>
    public void NoteError(Exception ex)
    {
        if (!_available) return;
        try { Tally.Error(ErrorSignature.From(ex, ErrorSignature.Daemon)); }
        catch { /* statistics never add a failure */ }
    }

    private async Task HandleDrainAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (!client.TryDeclareWindow(request) || !client.IsLocalWindow)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Only the BeagleTerm window may read usage counts",
                new { reason = "not-window" }, ct);
            return;
        }
        await client.ReplyAsync(request, TelemetryPayload.TallyToWire(Tally.Drain()), ct);
    }
}
