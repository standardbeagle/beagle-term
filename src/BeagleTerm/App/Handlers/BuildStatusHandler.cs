using System.Text.Json;
using BeagleTerm.Utilities;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// <c>build:status</c> → <c>build:status:result</c> <c>{app, daemon, deploy, deployError}</c>: the window's build chip
/// (docs/features/build-status.md). <c>app</c> is this process's own build — the one fact only it knows. Everything
/// else is the local daemon's answer to <c>build.status</c> passed through unchanged: its build, and what a deploy
/// pipeline says is coming, with the daemon's verdicts on it (stale, describes the running build).
///
/// <para>
/// No daemon yet, an older daemon without the method, or no answer in time: <c>daemon</c> and <c>deploy</c> are null
/// and <c>deployError</c> is <c>daemon-unavailable</c> — an allowlisted code, never an exception's text. The chip
/// still shows the app's build.
/// </para>
/// </summary>
internal sealed class BuildStatusHandler : IMessageHandler
{
    internal const string Method = "build:status";
    internal const string DaemonUnavailable = "daemon-unavailable";
    internal static readonly TimeSpan DaemonBudget = TimeSpan.FromSeconds(5);

    /// <summary>The codes passed on to the page; anything else a daemon says is reported as <c>invalid</c>.</summary>
    internal static readonly IReadOnlySet<string> DeployErrors = new HashSet<string>(StringComparer.Ordinal)
        { "unreadable", "too-large", "invalid", "unsupported-version", DaemonUnavailable };

    private readonly MessageSender _sender;
    private readonly Func<CancellationToken, Task<JsonElement?>> _askDaemon;
    private readonly BuildInfo _app;

    /// <param name="askDaemon">The local daemon's <c>build.status</c> result, or null when there is none.</param>
    public BuildStatusHandler(MessageSender sender, Func<CancellationToken, Task<JsonElement?>> askDaemon, BuildInfo? app = null)
    {
        _sender = sender;
        _askDaemon = askDaemon;
        // The web host's own assembly carries no channel; the window's, which it runs on, does.
        var window = typeof(BuildStatusHandler).Assembly;
        _app = app ?? BuildInfo.Of(System.Reflection.Assembly.GetEntryAssembly() ?? window) with { Channel = BuildInfo.Of(window).Channel };
    }

    public void Register(Action<string, Func<JsonElement, Task>> register) => register(Method, HandleAsync);

    internal async Task HandleAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        JsonElement? daemon = null;
        try
        {
            using var cts = new CancellationTokenSource(DaemonBudget);
            daemon = await _askDaemon(cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or IOException or InvalidOperationException or JsonException)
        {
            DiagnosticLog.Log($"[build:status] the local daemon did not answer: {ex.GetType().Name}");
        }

        var fields = new Dictionary<string, object?>(StringComparer.Ordinal) { ["app"] = _app.ToWire() };
        if (daemon is { ValueKind: JsonValueKind.Object } d)
        {
            fields["daemon"] = d.TryGetProperty("build", out var b) && b.ValueKind == JsonValueKind.Object ? b.Clone() : null;
            fields["deploy"] = d.TryGetProperty("deploy", out var dep) && dep.ValueKind == JsonValueKind.Object ? dep.Clone() : null;
            fields["deployError"] = d.TryGetProperty("deployError", out var e) && e.ValueKind == JsonValueKind.String
                ? (DeployErrors.Contains(e.GetString()!) ? e.GetString() : "invalid")
                : null;
        }
        else
        {
            fields["daemon"] = null;
            fields["deploy"] = null;
            fields["deployError"] = DaemonUnavailable;
        }
        _sender.Reply(Method, ids, fields);
    }
}
