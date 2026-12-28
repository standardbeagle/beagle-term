using System.Text.Json;
using BeagleTerm.App.Capabilities;
using BeagleTerm.Capabilities;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Handlers;

/// <summary>One host's answer to <c>project:summary</c>: its own daemon's summary, or why there is none.</summary>
internal sealed record ProjectSummaryHost(string HostKey, string Label, string Kind, ProjectSummaryResponse? Summary, string? Error,
    bool Unsupported = false);

/// <summary>
/// <c>project:summary {hostKey?, key?}</c>: what each project is doing, asked of every host this window is connected
/// to — this computer's daemon and each WSL/SSH daemon with a live bridge — through <see cref="ProjectSummaryProxy"/>.
/// Each host aggregates its own projects (<c>project.summary</c>); the page merges hosts by the window's project key,
/// the way it merges the project registry. With <c>hostKey</c> only that host is asked (the detail panel names
/// the host whose project it shows); <c>key</c> is that daemon's project key and asks for the detail answer.
/// A host with no live bridge is not connected to; a host that cannot answer says why. Never starts a connect.
///
/// <c>project:answerPrompt {hostKey, processId, promptId, choice, label}</c>: the user's press on a choice the summary
/// showed (<c>process.answerPrompt</c> on that host, which checks it against the screen). Asked of that host alone.
/// </summary>
internal sealed class ProjectSummaryMessageHandler : IMessageHandler
{
    private const int MaxKeyChars = 4200;
    private const int MaxLabelChars = 1000;

    private readonly MessageSender _sender;
    private readonly ConnectedHosts _hosts;

    public ProjectSummaryMessageHandler(MessageSender sender, Func<CancellationToken, Task<ISessionBridge>> localBridge,
        SessionManagerBridgeResolver routes)
    {
        _sender = sender;
        _hosts = new ConnectedHosts(localBridge, routes, nameof(ProjectSummaryMessageHandler));
    }

    /// <summary>How this backend declares itself a window to each daemon: the local desktop, or the web host's remote.</summary>
    public WindowDeclaration Window { get; init; } = WindowDeclaration.Local;

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("project:summary", HandleAsync);
        register("project:answerPrompt", AnswerPromptAsync);
    }

    private async Task HandleAsync(JsonElement payload)
    {
        await HandlerYield.OffReadThread();
        var ids = RequestIds.From(payload);
        var onlyHost = Str(payload, "hostKey", ConnectedHosts.MaxHostKeyChars);
        var key = Str(payload, "key", MaxKeyChars);
        if (key is not null && onlyHost is null)
        {
            _sender.ReplyError("project:summary", ids, "A project's detail names its host");
            return;
        }
        var request = new ProjectSummaryRequest(key, Window: true, Remote: Window.IsRemote ? true : null);
        try
        {
            var answers = await _hosts.AskAsync(onlyHost, async (bridge, ct) =>
            {
                var outcome = await new ProjectSummaryProxy(bridge).SummaryAsync(request, ct).ConfigureAwait(false);
                return (outcome.Result, outcome.Error, outcome.Unsupported);
            }).ConfigureAwait(false);
            var hosts = answers.Select(a => new ProjectSummaryHost(a.HostKey, a.Label, a.Kind, a.Result, a.Error, a.Unsupported)).ToArray();
            _sender.Reply("project:summary", ids, new Dictionary<string, object?> { ["hosts"] = hosts });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[ProjectSummaryMessageHandler] project:summary failed: {ex.GetType().Name}");
            _sender.ReplyError("project:summary", ids, ErrorSanitizer.ForClient(ex));
        }
    }

    private async Task AnswerPromptAsync(JsonElement payload)
    {
        await HandlerYield.OffReadThread();
        const string Method = "project:answerPrompt";
        var scope = ReplyScope.ForMethod(_sender, Method, RequestIds.From(payload));
        if (Str(payload, "hostKey", ConnectedHosts.MaxHostKeyChars) is not { } hostKey || Str(payload, "processId", 128) is not { } processId
            || Str(payload, "promptId", 64) is not { } promptId || Str(payload, "label", MaxLabelChars) is not { } label
            || !payload.TryGetProperty("choice", out var c) || c.ValueKind != JsonValueKind.Number || !c.TryGetInt32(out var choice))
        {
            scope.Error("Invalid request", "bad-request");
            return;
        }
        using var cts = new CancellationTokenSource(ConnectedHosts.PerHostBudget);
        var asked = false;
        try
        {
            var bridge = await _hosts.BridgeOfAsync(hostKey, cts.Token).ConfigureAwait(false);
            if (bridge is null)
            {
                scope.Error("Nothing was sent. This host is not connected.", "not-connected");
                return;
            }
            asked = true;
            var response = await bridge.SendRequestAsync("process.answerPrompt", new { processId, promptId, choice, label }, cts.Token).ConfigureAwait(false);
            if (response.Error is { } refusal)
            {
                var old = refusal.Code == JsonRpcProtocol.MethodNotFound;
                scope.Error(old ? "Nothing was sent. This host's session server is too old to answer from here." : refusal.Message ?? "Nothing was sent.",
                    old ? "unsupported" : RefusalReason.Of(refusal));
                return;
            }
            var confirmed = response.Result is { ValueKind: JsonValueKind.Object } result
                && result.TryGetProperty("confirmed", out var done) && done.ValueKind == JsonValueKind.True;
            scope.Result(new Dictionary<string, object?> { ["sent"] = true, ["confirmed"] = confirmed });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[ProjectSummaryMessageHandler] {Method} on {hostKey}: {ex.GetType().Name}");
            // Once the host was asked, no word is not a refusal: the answer may have been given.
            scope.Error(asked ? "The host did not say whether it was sent. Look at the terminal." : "Nothing was sent. The host could not be asked.",
                asked ? "no-word" : "not-connected");
        }
    }

    private static string? Str(JsonElement p, string name, int max) =>
        p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            && v.GetString() is { Length: > 0 } s && s.Length <= max && !s.Contains('\0') ? s : null;
}
