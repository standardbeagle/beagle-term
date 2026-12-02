using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Capabilities;

/// <summary>An <c>http.*</c> answer object, or why there is none. Never both.</summary>
internal sealed record HttpClientProxyResult(JsonElement? Result, string? Error);

/// <summary>
/// GUI-side thin forwarder for the HTTP client capability: hands an <c>http.*</c> request to the host
/// behind a session's bridge, which sends it, resolves its variables and secrets, and keeps the
/// collections. This class decides nothing about a request; the bridge makes local / WSL / SSH one call.
/// </summary>
internal sealed class HttpClientProxy
{
    /// <summary>Fields that identify the frontend request, not the question; never forwarded.</summary>
    internal static readonly IReadOnlySet<string> IdFields = new HashSet<string>(StringComparer.Ordinal)
    {
        "sessionId", "sessionManagerId", "correlationId", "requestId", "executionId", "desktopId", "processId",
    };

    private readonly ISessionBridge _bridge;

    public HttpClientProxy(ISessionBridge bridge) => _bridge = bridge;

    public async Task<HttpClientProxyResult> SendAsync(string method, JsonElement payload, CancellationToken cancellationToken = default)
    {
        var parameters = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (payload.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in payload.EnumerateObject())
            {
                if (IdFields.Contains(property.Name)) continue;
                parameters[property.Name] = property.Value.Clone();
            }
        }

        // No deadline of our own: an HTTP request may legitimately take minutes (curl -m), the
        // daemon heartbeats it, and the user's Cancel aborts it on every hop.
        var response = await _bridge.SendRequestAsync(method, parameters, cancellationToken).ConfigureAwait(false);
        if (response.IsError)
        {
            return new(null, response.Error?.Code == JsonRpcProtocol.MethodNotFound
                ? "The session server on this host is too old for the HTTP client; reconnect to update it"
                : string.IsNullOrEmpty(response.Error?.Message)
                    ? "The session's host could not answer the HTTP client request"
                    : response.Error!.Message);
        }
        if (response.Result is not { ValueKind: JsonValueKind.Object } result)
            return new(null, "The session's host returned a malformed answer");
        return new(result.Clone(), null);
    }
}
