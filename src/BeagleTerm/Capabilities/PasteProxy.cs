using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Capabilities;

/// <summary>Where the image was stored, or why it was not — never a path standing in for a failure.</summary>
internal sealed record SaveImageOutcome(SaveImageResponse? Result, string? Error);

/// <summary>
/// GUI-side thin forwarder for the paste capability: hands an image to the host behind a session's
/// bridge, which stores it and says where. The bridge is what makes local / WSL / SSH one call.
/// </summary>
internal sealed class PasteProxy
{
    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };

    private readonly ISessionBridge _bridge;

    public PasteProxy(ISessionBridge bridge) => _bridge = bridge;

    public async Task<SaveImageOutcome> SaveImageAsync(string base64, string mimeType, CancellationToken cancellationToken = default)
    {
        var response = await _bridge
            .SendRequestAsync(PasteCapabilityMethods.SaveImage, new SaveImageRequest(base64, mimeType), cancellationToken)
            .ConfigureAwait(false);
        if (response.IsError || response.Result is not { } result)
        {
            // An older daemon has no paste.saveImage; say what to do rather than "method not found".
            return new(null, response.Error?.Code == JsonRpcProtocol.MethodNotFound
                ? "The session server on this host is too old to accept pasted images; reconnect to update it"
                : string.IsNullOrEmpty(response.Error?.Message)
                    ? "The session's host could not store the image"
                    : response.Error!.Message);
        }

        try
        {
            return new(result.Deserialize<SaveImageResponse>(Options) ?? throw new JsonException(), null);
        }
        catch (JsonException)
        {
            return new(null, "The session's host returned a malformed answer");
        }
    }
}
