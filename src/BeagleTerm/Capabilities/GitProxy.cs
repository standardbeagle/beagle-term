using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Capabilities;

/// <summary>Thin GUI-side proxy for Git capability RPCs.</summary>
internal sealed class GitProxy
{
    /// <summary>
    /// The bridge's own deadline is on SILENCE and the daemon heartbeats a long request, so a
    /// <c>git fetch</c> to an unreachable remote never ends. This is a hard per-operation
    /// deadline on the GUI side, independent of the heartbeat.
    /// </summary>
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan NetworkTimeout = TimeSpan.FromSeconds(120);
    private static readonly HashSet<string> NetworkMethods = new(StringComparer.Ordinal)
    {
        GitCapabilityMethods.Fetch, GitCapabilityMethods.Push, GitCapabilityMethods.Pull,
    };

    private readonly ISessionBridge _bridge;
    private readonly TimeSpan? _requestTimeout;

    public GitProxy(ISessionBridge bridge) : this(bridge, null) { }

    internal GitProxy(ISessionBridge bridge, TimeSpan? requestTimeout)
    {
        _bridge = bridge;
        _requestTimeout = requestTimeout;
    }

    internal TimeSpan TimeoutFor(string method)
        => _requestTimeout ?? (NetworkMethods.Contains(method) ? NetworkTimeout : DefaultTimeout);

    public async Task<GitProxyResult> InvokeAsync(
        string method,
        JsonElement payload,
        string cwd,
        CancellationToken cancellationToken = default)
    {
        var parameters = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (payload.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in payload.EnumerateObject())
            {
                if (property.NameEquals("sessionId") || property.NameEquals("correlationId"))
                    continue;
                parameters[property.Name] = property.Value.Clone();
            }
        }
        parameters["cwd"] = cwd;

        var timeout = TimeoutFor(method);
        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, timeoutCts.Token);

        JsonRpcResponse response;
        try
        {
            response = await _bridge.SendRequestAsync(method, parameters, linkedCts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
            when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return new GitProxyResult(null,
                $"Git request timed out after {timeout.TotalSeconds:F0}s");
        }

        if (response.IsError)
            return new GitProxyResult(null, response.Error?.Message ?? "Git request failed");
        if (response.Result is not { ValueKind: JsonValueKind.Object } result)
            return new GitProxyResult(null, "Malformed Git response");
        return new GitProxyResult(result.Clone(), null);
    }
}

internal sealed record GitProxyResult(JsonElement? Payload, string? Error);
