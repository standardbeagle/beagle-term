using System.Text.Json;
using BeagleTerm.App.Crash;
using BeagleTerm.App.Reports;
using BeagleTerm.Utilities;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// The problem-report form's backend. Both messages take the same payload (title, description,
/// category, the include flags, <c>redact</c>, and <c>clientState</c>, the frontend's own recent errors
/// as a JSON object) and build the report through <see cref="ReportBuilder"/>:
/// <list type="bullet">
///   <item><c>report:preview</c> → <c>report:preview:result</c> <c>{markdown, stateJson, redacted}</c> — exactly what
///   would be sent, so the user reads the redacted text before choosing a destination.</item>
///   <item><c>report:save</c> → <c>report:save:result</c> <c>{path}</c> — writes <c>report.md</c> and <c>state.json</c>
///   into a new folder under <c>reports/</c> in the app's data directory. The location is fixed: a
///   renderer-supplied path would make this an arbitrary-file-write message.</item>
/// </list>
/// Nothing here touches the network. A report is the app's own diagnostics about itself (its log,
/// its version), not a session operation, so it reads local files directly, as the crash report does.
/// </summary>
internal sealed class ReportMessageHandler : IMessageHandler
{
    /// <summary>Report folders kept; older ones are removed when a new one is written.</summary>
    internal const int Retained = 20;

    private readonly MessageSender _sender;
    private readonly ReportBuilder _builder;
    private readonly string _directory;

    public ReportMessageHandler(MessageSender sender, ReportBuilder? builder = null, string? directory = null)
    {
        _sender = sender;
        _builder = builder ?? new ReportBuilder();
        _directory = directory ?? Path.Combine(CrashReport.DefaultDirectory, "reports");
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("report:preview", payload => { Preview(payload); return Task.CompletedTask; });
        register("report:save", payload => { Save(payload); return Task.CompletedTask; });
    }

    internal static ReportRequest ParseRequest(JsonElement payload)
    {
        string Str(string name, string fallback = "") =>
            payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String
                ? el.GetString() ?? fallback : fallback;
        bool Flag(string name, bool fallback) =>
            payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty(name, out var el) && el.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? el.GetBoolean() : fallback;

        string? client = null;
        if (payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("clientState", out var cs)
            && cs.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
            client = cs.GetRawText();

        return new ReportRequest
        {
            Title = Str("title"),
            Description = Str("description"),
            Category = Str("category", "bug"),
            IncludeEnvironment = Flag("includeEnvironment", true),
            IncludeLog = Flag("includeLog", true),
            IncludeClientState = Flag("includeClientState", true),
            Redact = Flag("redact", true),
            ClientStateJson = client,
        };
    }

    private void Preview(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        try
        {
            var bundle = _builder.Build(ParseRequest(payload));
            _sender.Reply("report:preview", ids, new Dictionary<string, object?>
            {
                ["markdown"] = bundle.Markdown,
                ["stateJson"] = bundle.StateJson,
                ["redacted"] = bundle.Redacted,
            });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"report:preview failed: {ex.GetType().Name}: {ex.Message}");
            _sender.ReplyError("report:preview", ids, "Could not build the report.");
        }
    }

    private void Save(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        try
        {
            var bundle = _builder.Build(ParseRequest(payload));
            Directory.CreateDirectory(_directory);
            var folder = Path.Combine(_directory, $"report-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "report.md"), bundle.Markdown);
            File.WriteAllText(Path.Combine(folder, "state.json"), bundle.StateJson);
            Prune();
            _sender.Reply("report:save", ids, new Dictionary<string, object?> { ["path"] = folder, ["redacted"] = bundle.Redacted });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"report:save failed: {ex.GetType().Name}: {ex.Message}");
            _sender.ReplyError("report:save", ids, "Could not save the report.");
        }
    }

    private void Prune()
    {
        try
        {
            foreach (var stale in new DirectoryInfo(_directory).GetDirectories("report-*")
                         .OrderByDescending(d => d.CreationTimeUtc).Skip(Retained))
            {
                try { stale.Delete(recursive: true); } catch { /* in use, or gone */ }
            }
        }
        catch { /* housekeeping */ }
    }
}
