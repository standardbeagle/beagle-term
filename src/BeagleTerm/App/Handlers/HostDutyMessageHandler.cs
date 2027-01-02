using System.Text.Json;
using BeagleTerm.App.Capabilities;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// The window's side of a host duty (work each connected host's session server does by itself): asks every host
/// (<see cref="ConnectedHosts"/>) how it stands, and one to do something. The daemon decides everything; its answer is carried as it
/// came, a refusal only when it is written for the user. The duty registers its messages and says its own words.
/// </summary>
internal abstract class HostDutyMessageHandler : IMessageHandler
{
    /// <summary>Longer than a daemon takes to answer, whatever it was asked to do.</summary>
    internal static readonly TimeSpan ActBudget = TimeSpan.FromSeconds(55);

    /// <summary>Daemon reasons whose message is written for the user.</summary>
    private static readonly HashSet<string> UserFacingReasons = ["bad-request", "not-found", "in-use", "failed", "pinned", "terminal-refused", "unsupported", "not-now", "gone", "disk", "too-many"];

    private readonly MessageSender _sender;
    private readonly ConnectedHosts _hosts;

    protected HostDutyMessageHandler(MessageSender sender, Func<CancellationToken, Task<ISessionBridge>> localBridge, SessionManagerBridgeResolver routes)
    {
        _sender = sender;
        _hosts = new ConnectedHosts(localBridge, routes, GetType().Name);
    }

    /// <summary>Set when the host does what it is asked for the user's window alone: what this window says it is.</summary>
    public WindowDeclaration? Window { get; init; }

    /// <summary>What to say of a host whose session server does not have the duty.</summary>
    protected abstract string TooOld { get; }

    /// <summary>What to say of a host that refused to say how it stands.</summary>
    protected abstract string NoList { get; }

    public abstract void Register(Action<string, Func<JsonElement, Task>> register);

    /// <summary>Asks every host and answers <c>{hosts: [...]}</c>.</summary>
    protected async Task ListAsync(string message, string rpc, JsonElement payload)
    {
        await HandlerYield.OffReadThread();
        var scope = ReplyScope.ForMethod(_sender, message, RequestIds.From(payload));
        try
        {
            var hosts = await _hosts.AskAsync(null, (bridge, ct) => new HostDutyProxy(bridge).ListAsync(rpc, TooOld, NoList, ct)).ConfigureAwait(false);
            scope.Result(new Dictionary<string, object?> { ["hosts"] = hosts });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[{GetType().Name}] {message} failed: {ex.GetType().Name}");
            scope.Error(ErrorSanitizer.ForClient(ex));
        }
    }

    /// <summary>Asks the host the payload names, with only these of its fields, and answers <c>{hostKey, result}</c>.</summary>
    protected async Task ActAsync(string message, string rpc, JsonElement payload, params string[] fields)
    {
        await HandlerYield.OffReadThread();
        var scope = ReplyScope.ForMethod(_sender, message, RequestIds.From(payload));
        if (JsonPayload.String(payload, "hostKey") is not { Length: > 0 and <= ConnectedHosts.MaxHostKeyChars } hostKey)
        {
            scope.Error("Invalid request", "bad-request");
            return;
        }
        using var cts = new CancellationTokenSource(ActBudget);
        try
        {
            if (await _hosts.BridgeOfAsync(hostKey, cts.Token).ConfigureAwait(false) is not { } bridge)
            {
                scope.Error(ConnectedHosts.NotConnected, "not-connected");
                return;
            }
            var args = fields.Where(f => payload.TryGetProperty(f, out var v) && v.ValueKind != JsonValueKind.Null)
                .ToDictionary(f => f, f => (object?)payload.GetProperty(f).Clone());
            Window?.Into(args);
            var response = await new HostDutyProxy(bridge).ActAsync(rpc, args, cts.Token).ConfigureAwait(false);
            if (response.Error is { } refusal)
            {
                var reason = RefusalReason.Of(refusal);
                scope.Error(refusal.Code == JsonRpcProtocol.MethodNotFound ? TooOld
                    : reason is not null && UserFacingReasons.Contains(reason) ? refusal.Message : "The host could not do that", reason);
                return;
            }
            scope.Result(new Dictionary<string, object?> { ["hostKey"] = hostKey, ["result"] = response.Result });
        }
        catch (OperationCanceledException)
        {
            // It was asked: no word is not a refusal.
            scope.Error("The host did not say in time whether it was done", "no-word");
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[{GetType().Name}] {message} on {hostKey}: {ex.GetType().Name}");
            scope.Error(ErrorSanitizer.ForClient(ex));
        }
    }
}
