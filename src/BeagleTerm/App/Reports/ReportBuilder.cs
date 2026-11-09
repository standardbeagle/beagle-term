using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using BeagleTerm.App.Crash;

namespace BeagleTerm.App.Reports;

/// <summary>What the user typed, and which items they allowed the report to include.</summary>
internal sealed record ReportRequest
{
    public string Title { get; init; } = "";
    public string Description { get; init; } = "";
    /// <summary>bug | crash | performance | idea | other. Free text is cut to a known word.</summary>
    public string Category { get; init; } = "bug";
    public bool IncludeEnvironment { get; init; } = true;
    public bool IncludeLog { get; init; } = true;
    /// <summary>Recent console errors, RPC failures, interruptions and the desktop layout summary: the frontend's own state, sent as JSON it gathered.</summary>
    public bool IncludeClientState { get; init; } = true;
    /// <summary>Scrub paths, names, hostnames, tokens and addresses. On unless the user turns it off.</summary>
    public bool Redact { get; init; } = true;
    /// <summary>The frontend's recent errors and layout summary, already a JSON document. Redacted here like everything else.</summary>
    public string? ClientStateJson { get; init; }
}

/// <summary>A finished report: the text a person reads, and the same facts as data for a script.</summary>
internal sealed record ReportBundle(string Markdown, string StateJson, bool Redacted);

/// <summary>
/// Gathers one problem report. It reads only what the user allowed (<see cref="ReportRequest"/>) and
/// puts everything it read through <see cref="Redactor"/> when redaction is on, so the preview the
/// user sees is exactly what a destination receives. Nothing here sends anything: destinations are
/// the caller's business, and "save a file" and "copy" need no setup and no network.
///
/// <para>
/// It never includes terminal contents, command history or file contents. Those are the things a
/// person did not mean to attach, and a report that needs them can say so in its description.
/// </para>
/// </summary>
internal sealed class ReportBuilder
{
    /// <summary>Lines of the GUI diagnostic log quoted in a report.</summary>
    internal const int LogTailLines = 200;

    private static readonly string[] Categories = ["bug", "crash", "performance", "idea", "other"];

    private readonly Redactor _redactor;
    private readonly Func<string?> _logPath;
    private readonly Func<DateTimeOffset> _now;

    public ReportBuilder(Redactor? redactor = null, Func<string?>? logPath = null, Func<DateTimeOffset>? now = null)
    {
        _redactor = redactor ?? Redactor.ForThisMachine();
        _logPath = logPath ?? (() => DiagnosticLog.CurrentPath);
        _now = now ?? (() => DateTimeOffset.Now);
    }

    public ReportBundle Build(ReportRequest request)
    {
        string Clean(string? text) => request.Redact ? _redactor.Redact(text) : text ?? "";

        var category = Categories.Contains(request.Category, StringComparer.OrdinalIgnoreCase)
            ? request.Category.ToLowerInvariant()
            : "other";
        var title = Clean(request.Title).Trim();
        if (title.Length == 0) title = "(no title)";

        var at = _now();
        var md = new StringBuilder();
        md.AppendLine($"# {title}");
        md.AppendLine();
        md.AppendLine($"Category: {category}  ");
        md.AppendLine($"Reported: {at:yyyy-MM-dd HH:mm:ss zzz}  ");
        md.AppendLine($"Redaction: {(request.Redact ? "on" : "OFF")}");
        md.AppendLine();
        md.AppendLine("## What happened");
        md.AppendLine();
        md.AppendLine(Clean(request.Description).Trim() is { Length: > 0 } d ? d : "(no description)");

        var state = new Dictionary<string, object?>
        {
            ["title"] = title,
            ["category"] = category,
            ["reportedAt"] = at.ToString("O"),
            ["redacted"] = request.Redact,
        };

        if (request.IncludeEnvironment)
        {
            var env = new Dictionary<string, string>
            {
                ["version"] = CrashReport.AppVersion(),
                ["os"] = RuntimeInformation.OSDescription,
                ["osArchitecture"] = RuntimeInformation.OSArchitecture.ToString(),
                ["runtime"] = RuntimeInformation.FrameworkDescription,
                ["instance"] = InstanceName(),
            };
            state["environment"] = env;
            md.AppendLine();
            md.AppendLine("## Environment");
            md.AppendLine();
            foreach (var (k, v) in env) md.AppendLine($"- {k}: {Clean(v)}");
        }

        if (request.IncludeClientState && !string.IsNullOrWhiteSpace(request.ClientStateJson))
        {
            var cleaned = Clean(request.ClientStateJson);
            state["client"] = TryParse(cleaned) ?? (object)cleaned;
            md.AppendLine();
            md.AppendLine("## Client state");
            md.AppendLine();
            md.AppendLine("```json");
            md.AppendLine(Pretty(cleaned));
            md.AppendLine("```");
        }

        if (request.IncludeLog)
        {
            var tail = CrashReport.LogTail(_logPath(), LogTailLines);
            if (tail.Count > 0)
            {
                var text = Clean(string.Join('\n', tail));
                state["logLines"] = tail.Count;
                md.AppendLine();
                md.AppendLine($"## Diagnostic log (last {tail.Count} lines)");
                md.AppendLine();
                md.AppendLine("```text");
                md.AppendLine(text);
                md.AppendLine("```");
            }
        }

        var json = JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true });
        return new ReportBundle(md.ToString(), json, request.Redact);
    }

    private static string InstanceName()
    {
        var instance = Environment.GetEnvironmentVariable("BEAGLETERM_INSTANCE");
        return string.IsNullOrEmpty(instance) ? "default" : instance;
    }

    private static JsonElement? TryParse(string json)
    {
        try { return JsonDocument.Parse(json).RootElement.Clone(); }
        catch (JsonException) { return null; }
    }

    private static string Pretty(string json)
        => TryParse(json) is { } el ? JsonSerializer.Serialize(el, new JsonSerializerOptions { WriteIndented = true }) : json;
}
