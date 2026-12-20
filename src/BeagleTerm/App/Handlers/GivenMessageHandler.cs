using System.Text.Json;
using BeagleTerm.Messaging;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// What the user gives for a host that is away (docs/features/process-messaging.md, "Answers and settings"): relayed to THIS computer's daemon,
/// which keeps it and judges it (<c>MessageRpcHandler.Given</c>). Nothing is decided here.
///
/// <list type="bullet">
/// <item><c>delivery:give {id, host, kind, to, title?, data}</c> → <c>delivery.give</c>. A paired device's frame carries the device's id in <c>device</c>,
/// put there by the web host and never by the device (<c>DeviceSocketHub</c>).</item>
/// <item><c>delivery:takeBack {id}</c> → <c>delivery.takeBack</c>.</item>
/// <item><c>delivery:given</c> → <c>delivery.given {subscribe}</c>: what waits and what became of it, then <c>delivery:givenChanged</c> (<see cref="SmHandler"/>'s router).</item>
/// </list>
/// </summary>
/// <param name="local">This computer's daemon, its notifications wired.</param>
/// <param name="key">The phone service's key; read only in a remote window, to show the daemon whose connection this is (<see cref="CourierProof"/>).</param>
internal sealed class GivenMessageHandler(MessageSender sender, Func<CancellationToken, Task<ISessionBridge>> local, Func<string?> key) : IMessageHandler
{
    private const int MaxDataChars = 24 * 1024;

    public WindowDeclaration Window { get; init; } = WindowDeclaration.Local;

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("delivery:give", p => RelayAsync("delivery:give", "delivery.give", p, GiveArgs(p)));
        register("delivery:takeBack", p => RelayAsync("delivery:takeBack", "delivery.takeBack", p, Str(p, "id", 64) is { } id ? new() { ["id"] = id } : null));
        register("delivery:given", p => RelayAsync("delivery:given", "delivery.given", p, new() { ["subscribe"] = true }));
    }

    private Dictionary<string, object?>? GiveArgs(JsonElement p)
    {
        if (p.ValueKind != JsonValueKind.Object || !p.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
            || data.GetRawText().Length > MaxDataChars) return null;
        var args = new Dictionary<string, object?> { ["data"] = data.Clone() };
        foreach (var (name, max) in new[] { ("id", 64), ("host", 512), ("kind", 64), ("to", 4200) })
            if (Str(p, name, max) is { } value) args[name] = value;
            else return null;
        if (Str(p, "title", 1000) is { } title) args["title"] = title;
        if (Window.IsRemote && Str(p, "device", 256) is { } device) args["device"] = device;
        return args;
    }

    private async Task RelayAsync(string method, string rpcMethod, JsonElement payload, Dictionary<string, object?>? args)
    {
        var scope = ReplyScope.ForMethod(sender, method, RequestIds.From(payload));
        if (args is null)
        {
            scope.Error("Invalid request", "bad-request");
            return;
        }
        try
        {
            var reply = await SendAsync(rpcMethod, args, GuiRequestCancellation.Token);
            if (reply.Error is { } refusal)
            {
                if (refusal.Code == JsonRpcProtocol.MethodNotFound)
                    scope.Error("This computer's session server is too old to keep that. Update BeagleTerm", "unsupported");
                // With the item that waits already: the page then shows that answer.
                else scope.Error(refusal.Message ?? "Not saved", Reason(refusal),
                    refusal.Data is { ValueKind: JsonValueKind.Object } d && d.TryGetProperty("item", out var item) && item.ValueKind == JsonValueKind.Object
                        ? new Dictionary<string, object?> { ["item"] = item.Clone() } : null);
                return;
            }
            var result = new Dictionary<string, object?>(StringComparer.Ordinal);
            if (reply.Result is { ValueKind: JsonValueKind.Object } o)
                foreach (var prop in o.EnumerateObject()) result[prop.Name] = prop.Value.Clone();
            scope.Result(result);
        }
        catch (OperationCanceledException) when (GuiRequestCancellation.Token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[GivenMessageHandler] {rpcMethod} failed: {ex.GetType().Name}");
            scope.Error($"This computer's session server did not answer: {ErrorSanitizer.ForClient(ex)}", BridgeRequestPipeline.Unreachable);
        }
    }

    /// <summary>
    /// The user removed a paired device: what it gave and is not handed over is taken back (<c>delivery.cancelDevice</c>). False: this computer's
    /// daemon was not reached or did not take it, so it has to be asked again.
    /// </summary>
    public async Task<bool> CancelDeviceAsync(string device, CancellationToken ct)
    {
        try
        {
            var reply = await SendAsync("delivery.cancelDevice", new() { ["device"] = device }, ct).ConfigureAwait(false);
            // A daemon from before this has nothing of any device.
            return reply.Error is null || reply.Error.Code == JsonRpcProtocol.MethodNotFound;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            DiagnosticLog.Log($"[GivenMessageHandler] delivery.cancelDevice failed: {ex.GetType().Name}");
            return false;
        }
    }

    /// <summary>Asked by a remote window, the daemon first wants to know that this is the user's phone service; its refusal names the host the proof is for.</summary>
    private async Task<JsonRpcResponse> SendAsync(string method, Dictionary<string, object?> args, CancellationToken ct)
    {
        var bridge = await local(ct).ConfigureAwait(false);
        Window.Into(args);
        var reply = await bridge.SendRequestAsync(method, args, ct).ConfigureAwait(false);
        if (!Window.IsRemote || reply.Error is not { } no || Reason(no) != "not-window" || no.Data is not { ValueKind: JsonValueKind.Object } d
            || Str(d, "hostId", 64) is not { } host || key() is not { } k || !CourierProof.IsWellFormed(k)) return reply;
        args["proof"] = CourierProof.For(k, host);
        return await bridge.SendRequestAsync(method, args, ct).ConfigureAwait(false);
    }

    private static string? Reason(JsonRpcError refusal) =>
        refusal.Data is { ValueKind: JsonValueKind.Object } d ? Str(d, "reason", 32) : null;

    private static string? Str(JsonElement p, string name, int max) =>
        p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            && v.GetString() is { Length: > 0 } s && s.Length <= max && !s.Contains('\0') ? s : null;
}
