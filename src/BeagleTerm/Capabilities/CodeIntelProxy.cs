using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Capabilities;

/// <summary>A code-intelligence answer object, or why there is none. Never both.</summary>
internal sealed record CodeIntelProxyResult(JsonElement? Result, string? Error);

/// <summary>
/// GUI-side thin forwarder for the code-intelligence capability: hands a <c>code.*</c> request to
/// the host behind a session's bridge. The host resolves the root, picks the provider and parses
/// its answer; this class knows none of that. The bridge is what makes local / WSL / SSH one call.
/// </summary>
internal sealed class CodeIntelProxy
{
    /// <summary>
    /// Above the daemon's own worst case: a first <c>code.status</c> may start an index server and
    /// wait for it to listen. Deadlines are on silence on both hops; this only stops a request a
    /// broken bridge would otherwise hold forever.
    /// </summary>
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(120);

    /// <summary>Fields that identify the frontend request, not the question; never forwarded.</summary>
    internal static readonly IReadOnlySet<string> IdFields = new HashSet<string>(StringComparer.Ordinal)
    {
        "sessionId", "sessionManagerId", "correlationId", "requestId", "executionId", "desktopId", "processId",
    };

    private readonly ISessionBridge _bridge;
    private readonly TimeSpan _timeout;

    public CodeIntelProxy(ISessionBridge bridge, TimeSpan? timeout = null)
    {
        _bridge = bridge;
        _timeout = timeout ?? DefaultTimeout;
    }

    public async Task<CodeIntelProxyResult> SendAsync(string method, JsonElement payload, CancellationToken cancellationToken = default)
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

        using var timeoutCts = new CancellationTokenSource(_timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        JsonRpcResponse response;
        try
        {
            response = await _bridge.SendRequestAsync(method, parameters, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return new(null, $"Code-intelligence request timed out after {_timeout.TotalSeconds:F0}s");
        }

        if (response.IsError)
        {
            // An older daemon has no code.*; say what to do rather than "method not found".
            return new(null, response.Error?.Code == JsonRpcProtocol.MethodNotFound
                ? "The session server on this host is too old for code intelligence; reconnect to update it"
                : string.IsNullOrEmpty(response.Error?.Message)
                    ? "The session's host could not answer the code-intelligence request"
                    : response.Error!.Message);
        }
        if (response.Result is not { ValueKind: JsonValueKind.Object } result)
            return new(null, "The session's host returned a malformed answer");
        return new(result.Clone(), null);
    }
}
