using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Capabilities;

/// <summary>An answer from the host's serve capability, or the reason there is none.</summary>
internal sealed record ServeOutcome<T>(T? Result, string? Error) where T : class;

/// <summary>
/// GUI-side thin forwarder for the serve capability (docs/features/serve.md): asks the host behind a session's bridge
/// what a file or folder can be served with, and waits for a started entry to listen. Detection, the commands and the
/// running state are the host's; the bridge makes local / WSL / SSH the same call.
/// </summary>
internal sealed class ServeProxy
{
    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };

    private readonly ISessionBridge _bridge;

    public ServeProxy(ISessionBridge bridge) => _bridge = bridge;

    public Task<ServeOutcome<ServeDetectResponse>> DetectAsync(string path, CancellationToken cancellationToken = default) =>
        AskAsync<ServeDetectResponse>(ServeCapabilityMethods.Detect, new ServeDetectRequest(path), cancellationToken);

    public Task<ServeOutcome<ServeWaitListeningResponse>> WaitListeningAsync(ServeWaitListeningRequest request,
        CancellationToken cancellationToken = default) =>
        AskAsync<ServeWaitListeningResponse>(ServeCapabilityMethods.WaitListening, request, cancellationToken);

    private async Task<ServeOutcome<T>> AskAsync<T>(string method, object request, CancellationToken cancellationToken) where T : class
    {
        var response = await _bridge.SendRequestAsync(method, request, cancellationToken).ConfigureAwait(false);
        if (response.IsError || response.Result is not { } result)
        {
            return new(null, response.Error?.Code switch
            {
                JsonRpcProtocol.MethodNotFound => "This host's session server is too old to serve files",
                JsonRpcProtocol.InvalidParams when !string.IsNullOrEmpty(response.Error!.Message) => response.Error.Message,
                _ => "The host could not say how to serve this",
            });
        }
        try
        {
            return new(result.Deserialize<T>(Options) ?? throw new JsonException(), null);
        }
        catch (JsonException)
        {
            return new(null, "The host returned a malformed answer");
        }
    }
}
