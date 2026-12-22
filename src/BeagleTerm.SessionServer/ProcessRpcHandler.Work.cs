using System.Text.Json;
using BeagleTerm.SessionServer.Checks;
using BeagleTerm.SessionServer.Projects;
using BeagleTerm.SessionServer.Work;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// <c>process.describeWork</c>: what a background command or a PowerShell job is (<see cref="WorkKindRule"/>). Those
/// are kept by the window's backend and its sessions, not here, so the caller passes the command line; the rule and the
/// config it reads stay on the host the work runs on. A terminal needs no asking: its row carries the answer.
/// A run that failed may be sent with the end of its output, and is answered with what the run found
/// (<see cref="WorkFindings"/>).
/// </summary>
internal sealed partial class ProcessRpcHandler
{
    /// <summary>The <c>dock</c> lines that apply in a directory (<see cref="ProjectConfigService.DockLinesFor"/>), once wired.</summary>
    internal Func<string?, IReadOnlyList<DockLine>>? DockLinesFor { get; set; }

    /// <summary>The configured check recognizers for a directory, as the Checks chip is given them, once wired.</summary>
    internal Func<string?, IReadOnlyList<ConfiguredRecognizer>>? RecognizersFor { get; set; }

    internal const int MaxDescribed = 128;
    private const int MaxDescribedChars = 4096;
    internal const int MaxOutputsRead = 8;

    /// <summary>A terminal's kind, from what it runs now: read after its activity, which refreshes the agent lookup.</summary>
    private WorkKind WorkOf(ManagedProcess managed) =>
        Describe(new WorkFacts(managed.Model.Command, managed.Model.Args, managed.DetectedAgent, managed.IsFullScreen, HasTerminal: managed.HasScreen),
            managed.LaunchCwd);

    private WorkKind Describe(WorkFacts facts, string? cwd)
    {
        var (lines, recognizers) = WorkConfig(cwd);
        return WorkKindRule.Describe(facts, lines, recognizers);
    }

    private (IReadOnlyList<DockLine>? Lines, IReadOnlyList<ConfiguredRecognizer>? Recognizers) WorkConfig(string? cwd)
    {
        IReadOnlyList<DockLine>? lines = null;
        IReadOnlyList<ConfiguredRecognizer>? recognizers = null;
        // Config that cannot be read costs the user their own lines, never the item.
        try
        {
            lines = DockLinesFor?.Invoke(cwd);
            recognizers = RecognizersFor?.Invoke(cwd);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ServerLog.Log($"dock kinds: config not read: {ex.GetType().Name}");
        }
        return (lines, recognizers);
    }

    private async Task HandleDescribeWork(ServerClient client, JsonRpcRequest request, CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;
        if (request.GetParam("items") is not { ValueKind: JsonValueKind.Array } items || items.GetArrayLength() > MaxDescribed)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, $"items takes at most {MaxDescribed} commands", cancellationToken);
            return;
        }
        var kinds = new Dictionary<string, object>(StringComparer.Ordinal);
        var read = 0;
        var findings = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || Text(item, "key") is not { Length: > 0 and <= 256 } key) continue;
            var command = Text(item, "command") is { } line ? line.Length > MaxDescribedChars ? line[..MaxDescribedChars] : line : null;
            var cwd = Text(item, "cwd") is { Length: <= MaxDescribedChars } dir && Path.IsPathFullyQualified(dir) ? dir : null;
            var isJob = item.TryGetProperty("job", out var job) && job.ValueKind == JsonValueKind.True;
            var (lines, recognizers) = WorkConfig(cwd);
            kinds[key] = WorkKindRule.Describe(new WorkFacts(command, IsJob: isJob), lines, recognizers).Wire();
            // Reading an output costs time in its length, so a request carries only a few.
            if (Text(item, "output") is not { Length: > 0 } output || read++ >= MaxOutputsRead) continue;
            var cut = item.TryGetProperty("outputCut", out var c) && c.ValueKind == JsonValueKind.True;
            if (WorkFindings.Read(command, output, cut, recognizers) is { } found)
                findings[key] = new { failed = found.Failed, errors = found.Errors };
        }
        await client.WriteResponseAsync(request.Id, new { kinds, findings }, cancellationToken);

        static string? Text(JsonElement el, string name) =>
            el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }
}
