using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// <c>psremote:list-sessions {uri}</c> → <c>psremote:sessions</c>: the PowerShell sessions the user
/// has on a WinRM host — disconnected ones included, and ones started outside BeagleTerm — each
/// with the <c>psremote://…?session=&lt;id&gt;</c> URI that attaches to it. A relay: the local daemon
/// asks the host (<c>sm.remoteSessions</c>), because the daemon is what opens and owns remote
/// runspaces. A profile whose credential is prompted is asked for it here as at connect.
/// </summary>
internal sealed class PsRemoteSessionsRelay
{
    private readonly MessageSender _sender;
    private readonly BridgeRequestPipeline _pipeline;
    private readonly CredentialPromptService _credentials;

    public PsRemoteSessionsRelay(MessageSender sender, BridgeRequestPipeline pipeline)
    {
        _sender = sender;
        _pipeline = pipeline;
        _credentials = new CredentialPromptService(sender);
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
        => register("psremote:list-sessions", HandleAsync);

    private async Task HandleAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var scope = ReplyScope.On(_sender, "psremote:error", ids, resultType: "psremote:sessions");
        var uri = payload.TryGetProperty("uri", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
        if (string.IsNullOrEmpty(uri))
        {
            scope.Error("uri is required");
            return;
        }

        TransportConfig? config;
        try { config = TransportConfig.Parse(uri); }
        catch (ArgumentException ex)
        {
            scope.Error(ex.Message);
            return;
        }
        if (config is not { ServedByLocalDaemon: true } || config.ConnectionKey == TransportConfig.LocalConnectionKey)
        {
            scope.Error("uri must be a psremote:// URI");
            return;
        }

        var rpcParams = new Dictionary<string, object?> { ["uri"] = config.Uri };
        for (var asked = 0; ; asked++)
        {
            // The unnamed route is the local daemon: it, not this process, reaches the host.
            var reply = await _pipeline.SendAsync(null, "sm.remoteSessions", rpcParams, scope);
            rpcParams.Remove("credential");
            if (reply.Answered) return;
            if (reply.IsRefused)
            {
                if (reply.Refusal!.Code == JsonRpcProtocol.CredentialRequired && asked < SmConnectHandler.MaxCredentialPrompts)
                {
                    try
                    {
                        var password = await _credentials.PromptAsync(reply.Refusal.Message ?? "Password:", CredentialHost.Of(config));
                        rpcParams["credential"] = new Dictionary<string, object?> { ["password"] = password };
                        continue;
                    }
                    catch (OperationCanceledException)
                    {
                        scope.Error($"Listing sessions on {config.HostLabel} was cancelled: no password was given");
                        return;
                    }
                }
                scope.Error(reply.Refusal.Message ?? "Could not list the host's sessions");
                return;
            }
            if (!reply.TryGetResult(out var result))
            {
                scope.Error(BridgeRefusals.NoResult("sm.remoteSessions"));
                return;
            }
            var fields = MessageSenderReplyExtensions.Flatten(result);
            fields["connectionKey"] = config.ConnectionKey;
            scope.Result(fields);
            return;
        }
    }
}
