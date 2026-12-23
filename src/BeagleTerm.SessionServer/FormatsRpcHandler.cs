using System.Text.Json;
using BeagleTerm.Formatting;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// <c>formats.report {window, locale, timeZone, hourCycle, firstDay, usedAgoMs?, seq?}</c>: a window says how its user
/// reads dates and times and how long ago they last used it (left out: not yet). <c>formats.get</c>: what this host writes in now, for anyone (<see cref="ViewerFormatsBook"/> has the rule).
/// </summary>
internal sealed class FormatsRpcHandler : RpcHandlerBase
{
    public const string ReportMethod = "formats.report";
    public const string GetMethod = "formats.get";
    private const double MaxAgoMs = 365.0 * 24 * 60 * 60 * 1000;

    internal ViewerFormatsBook Book { get; }

    public FormatsRpcHandler(ViewerFormatsBook book)
    {
        Book = book;
        Register("formats.report", RpcWork.Plumbing, HandleReportAsync);
        Register("formats.get", RpcWork.Plumbing, (client, request, ct) => client.ReplyAsync(request, ToWire(Book.Now), ct));
    }

    public void CleanupClient(string clientId) => Book.Forget(clientId);

    internal static object ToWire(ViewerFormatsBook.Current c) => new
    {
        locale = c.Formats.Locale, timeZone = c.Formats.TimeZone, hourCycle = c.Formats.HourCycle, firstDay = c.Formats.FirstDay,
        source = c.Source, at = c.At?.UtcDateTime,
    };

    private async Task HandleReportAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (!client.TryDeclareWindow(request))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Only a BeagleTerm window reports its user's formats",
                new { reason = "not-window" }, ct);
            return;
        }
        var (formats, wrong) = ViewerFormats.From(request.GetStringParam("locale"), request.GetStringParam("timeZone"),
            request.GetStringParam("hourCycle"), GetIntParam(request, "firstDay"));
        if (formats is null)
        {
            // The field, never its value: the value says where someone is, and errors are logged.
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, $"This host does not know the reported {wrong}",
                new { reason = "invalid", field = wrong }, ct);
            return;
        }
        TimeSpan? usedAgo = Number(request, "usedAgoMs") is { } ms ? TimeSpan.FromMilliseconds(Math.Clamp(ms, 0, MaxAgoMs)) : null;
        var kept = Book.Put(client.Id, formats, usedAgo, (long)(Number(request, "seq") ?? 0), () => client.DisconnectCleanupStarted, out _);
        await client.ReplyAsync(request, new { kept, current = ToWire(Book.Now) }, ct);
    }

    private static double? Number(JsonRpcRequest request, string name) =>
        request.Params is { ValueKind: JsonValueKind.Object } p && p.TryGetProperty(name, out var v)
        && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var n) && double.IsFinite(n) ? n : null;
}
