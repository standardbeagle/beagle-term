using System.Text.Json;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// <c>formats:report {locale, timeZone, hourCycle, firstDay, page, usedAgoMs?}</c>: how the page's user reads dates and times. Passed
/// to every host as it is; each host checks it (<c>formats.report</c>). Nothing is answered: the page formats by itself.
/// </summary>
internal sealed class FormatsMessageHandler(DaemonDesktopBackend desktops) : IMessageHandler
{
    internal const string ReportMethod = "formats:report";
    private const int MaxChars = 64;
    private const long MaxAgoMs = 365L * 24 * 60 * 60 * 1000;

    public void Register(Action<string, Func<JsonElement, Task>> register) => register(ReportMethod, HandleAsync);

    private Task HandleAsync(JsonElement p)
    {
        if (Text(p, "page") is not { } page || Text(p, "locale") is not { } locale || Text(p, "timeZone") is not { } zone || Text(p, "hourCycle") is not { } cycle
            || !p.TryGetProperty("firstDay", out var d) || d.ValueKind != JsonValueKind.Number || !d.TryGetInt32(out var firstDay))
            return Task.CompletedTask;
        TimeSpan? usedAgo = p.TryGetProperty("usedAgoMs", out var u) && u.ValueKind == JsonValueKind.Number && u.TryGetInt64(out var ms)
            ? TimeSpan.FromMilliseconds(Math.Clamp(ms, 0, MaxAgoMs)) : null;
        return desktops.ReportFormatsAsync(page, locale, zone, cycle, firstDay, usedAgo);
    }

    private static string? Text(JsonElement p, string name) =>
        p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
        && v.GetString() is { Length: > 0 and <= MaxChars } s ? s : null;
}
