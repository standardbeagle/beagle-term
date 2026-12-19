using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using BeagleTerm.Telemetry;

namespace BeagleTerm.App.Telemetry;

/// <summary>A feedback message as the user will see it before sending, in both of its destinations.</summary>
internal sealed record FeedbackDraft(JsonObject Payload, string GitHubUrl, IReadOnlyList<string> Problems);

/// <summary>
/// "Send feedback": the user's own words, plus — only if they tick it — a diagnostics bundle they read
/// before it goes anywhere: the app facts, a handful of settings that are choices from a list (never a
/// path, a font name or anything typed), and the recent error signatures. The bundle is built from the
/// same vocabulary as usage statistics and held to the schema's <c>feedback</c> shape.
///
/// <para>
/// It goes to the collector (<c>POST /v1/feedback</c>, not tied to the install id) or into a GitHub
/// issue the user files themselves from their browser, whichever they pick.
/// </para>
/// </summary>
internal static class FeedbackBuilder
{
    public const int MaxTextChars = 4000;
    public const string IssuesUrl = "https://github.com/standardbeagle/beagle-term/issues/new";
    /// <summary>Browsers and GitHub both accept about this much in a URL; the text is cut to fit.</summary>
    public const int MaxGitHubUrlChars = 7500;

    private static readonly string[] Kinds = ["bug", "idea", "question", "other"];

    /// <summary>Settings that may be included, each a choice from a short list.</summary>
    internal static readonly string[] SettingKeys =
    [
        "settings.appearance.mode", "settings.clipboard.write", "settings.clipboard.read", "settings.inputPosition",
        "settings.psbashrc.mode", "settings.claude.tui", "settings.debug.diagnostics", "settings.attention.sound",
    ];

    private static readonly Regex SettingValue = new("^[a-z0-9-]{1,24}$", RegexOptions.CultureInvariant);

    public static FeedbackDraft Build(string? kind, string? text, bool includeDiagnostics, AppFacts app,
        Func<string, string?> setting, string telemetryMode, IReadOnlyList<ErrorCount> recentErrors, TelemetrySchema schema)
    {
        var k = Kinds.Contains(kind ?? "", StringComparer.Ordinal) ? kind! : "other";
        var body = Normalize(text);
        var payload = new JsonObject { ["schema"] = 1, ["kind"] = k, ["text"] = body };
        if (includeDiagnostics)
        {
            var settings = new JsonObject();
            foreach (var key in SettingKeys)
            {
                var v = setting(key)?.Trim().ToLowerInvariant();
                // A value that is not a plain word is left out, never cleaned up into one.
                if (v is not null && SettingValue.IsMatch(v)) settings[key] = v;
            }
            settings["telemetry"] = telemetryMode;
            payload["diagnostics"] = new JsonObject
            {
                ["app"] = TelemetryPayload.App(app),
                ["settings"] = settings,
                ["errors"] = new JsonArray(recentErrors.Take(TelemetryTally.MaxErrorSignatures)
                    .Select(e => (JsonNode)TelemetryPayload.Error(e)).ToArray()),
            };
        }
        using var doc = JsonDocument.Parse(payload.ToJsonString());
        var problems = schema.ValidateFeedback(doc.RootElement);
        return new FeedbackDraft(payload, GitHubUrl(k, body, payload["diagnostics"]), problems);
    }

    /// <summary>Trimmed, line endings unified, control characters other than newline and tab removed, capped.</summary>
    internal static string Normalize(string? text)
    {
        var s = (text ?? "").Replace("\r\n", "\n").Replace('\r', '\n');
        var sb = new StringBuilder(Math.Min(s.Length, MaxTextChars));
        foreach (var c in s)
        {
            if (sb.Length >= MaxTextChars) break;
            if (c is '\n' or '\t' || !char.IsControl(c)) sb.Append(c);
        }
        return sb.ToString().Trim();
    }

    /// <summary>
    /// A new-issue link with the title and body filled in. Nothing is sent by opening it: GitHub shows
    /// the form, and the user edits and submits it themselves.
    /// </summary>
    internal static string GitHubUrl(string kind, string text, JsonNode? diagnostics)
    {
        var firstLine = text.Split('\n', 2)[0].Trim();
        var title = firstLine.Length == 0 ? $"Feedback ({kind})" : firstLine.Length > 80 ? firstLine[..80] + "…" : firstLine;
        var diag = diagnostics is null ? "" :
            "\n\n<details><summary>Diagnostics (reviewed before sending)</summary>\n\n```json\n"
            + diagnostics.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n```\n</details>\n";

        string Url(string body) =>
            $"{IssuesUrl}?labels={Uri.EscapeDataString(kind == "bug" ? "bug" : "feedback")}&title={Uri.EscapeDataString(title)}&body={Uri.EscapeDataString(body)}";

        var url = Url(text + diag);
        if (url.Length <= MaxGitHubUrlChars) return url;
        // Too long for a link: cut the text (diagnostics are small and bounded) until it fits.
        var cut = text;
        while (cut.Length > 0 && url.Length > MaxGitHubUrlChars)
        {
            cut = cut[..Math.Max(0, cut.Length - Math.Max(64, (url.Length - MaxGitHubUrlChars) / 2))];
            url = Url(cut + "\n\n(cut to fit a link)" + diag);
        }
        return url.Length <= MaxGitHubUrlChars ? url : Url("(too long for a link)");
    }
}
