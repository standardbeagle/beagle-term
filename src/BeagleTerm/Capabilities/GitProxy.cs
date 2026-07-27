using System.Text.Json;
using BeagleTerm.Pty.Transport;

namespace BeagleTerm.App.Capabilities;

/// <summary>Thin GUI-side proxy for Git capability RPCs.</summary>
internal sealed class GitProxy
{
    private readonly ISessionBridge _bridge;

    public GitProxy(ISessionBridge bridge) => _bridge = bridge;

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

        var response = await _bridge.SendRequestAsync(method, parameters, cancellationToken)
            .ConfigureAwait(false);
        if (response.IsError)
            return new GitProxyResult(null, response.Error?.Message ?? "Git request failed");
        if (response.Result is not { ValueKind: JsonValueKind.Object } result)
            return new GitProxyResult(null, "Malformed Git response");
        return new GitProxyResult(result.Clone(), null);
    }
}

internal sealed record GitProxyResult(JsonElement? Payload, string? Error);
