using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Capabilities;

/// <summary>The look at this computer, or why there is none. <see cref="Gone"/>: the host no longer keeps that look.</summary>
internal sealed record StartOutcome(StartFoundResponse? Result, string? Error, bool Gone = false);

/// <summary>
/// GUI-side thin forwarder for the start capability (docs/features/start-page.md). What was found, and in what order, is the
/// session server's answer.
/// </summary>
internal sealed class StartProxy(ISessionBridge bridge)
{
    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };

    public async Task<StartOutcome> FoundAsync(StartFoundRequest request, CancellationToken ct = default)
    {
        var response = await bridge.SendRequestAsync(StartCapabilityMethods.Found, request, ct).ConfigureAwait(false);
        if (response.IsError || response.Result is not { } result)
            return new(null, response.Error?.Code == JsonRpcProtocol.MethodNotFound
                ? "The session server on this computer is too old to check what is available"
                : "Could not check what is on this computer", Gone: response.Error?.Code == JsonRpcProtocol.InvalidParams);
        try
        {
            return new(result.Deserialize<StartFoundResponse>(Options) ?? throw new JsonException(), null);
        }
        catch (JsonException)
        {
            return new(null, "Could not check what is on this computer");
        }
    }
}
