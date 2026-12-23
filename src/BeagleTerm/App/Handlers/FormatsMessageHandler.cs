using System.Text.Json;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// <c>formats:report {locale, timeZone, hourCycle, firstDay, used}</c>: how the page's user reads dates and times. Passed
/// to every host as it is; each host checks it (<c>formats.report</c>). Nothing is answered: the page formats by itself.
/// </summary>
internal sealed class FormatsMessageHandler(DaemonDesktopBackend desktops) : IMessageHandler
{
    internal const string ReportMethod = "formats:report";
    private const int MaxChars = 64;

    public void Register(Action<string, Func<JsonElement, Task>> register) => register(ReportMethod, HandleAsync);

    private Task HandleAsync(JsonElement p)
    {
        if (Text(p, "locale") is not { } locale || Text(p, "timeZone") is not { } zone || Text(p, "hourCycle") is not { } cycle
            || !p.TryGetProperty("firstDay", out var d) || d.ValueKind != JsonValueKind.Number || !d.TryGetInt32(out var firstDay))
            return Task.CompletedTask;
        var used = p.TryGetProperty("used", out var u) && u.ValueKind == JsonValueKind.True;
        return desktops.ReportFormatsAsync(locale, zone, cycle, firstDay, used);
    }

    private static string? Text(JsonElement p, string name) =>
        p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
        && v.GetString() is { Length: > 0 and <= MaxChars } s ? s : null;
}
