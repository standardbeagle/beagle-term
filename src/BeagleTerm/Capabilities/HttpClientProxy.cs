using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.Capabilities;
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
        if (method == HttpCapabilityMethods.CollectionsSaveRequest && response.Error?.Code == JsonRpcProtocol.MethodNotFound)
            return await SaveRequestIntoCollectionAsync(parameters, cancellationToken).ConfigureAwait(false);
        return Answer(response);
    }

    /// <summary>
    /// <c>http.collections.saveRequest</c> on a host from before it: the collection as the host holds it now, with the
    /// one request put in, saved whole. Another window's save between the two can still be lost there; the host's own
    /// method has no such gap.
    /// </summary>
    private async Task<HttpClientProxyResult> SaveRequestIntoCollectionAsync(
        Dictionary<string, object?> parameters, CancellationToken cancellationToken)
    {
        if (parameters.GetValueOrDefault("collection") is not JsonElement { ValueKind: JsonValueKind.String } name
            || parameters.GetValueOrDefault("item") is not JsonElement { ValueKind: JsonValueKind.Object } given)
            return new(null, "'collection' and 'item' are required");

        var listed = Answer(await _bridge.SendRequestAsync(HttpCapabilityMethods.CollectionsList,
            new Dictionary<string, object?>(StringComparer.Ordinal), cancellationToken).ConfigureAwait(false));
        if (listed.Result is not { } list) return listed;
        // What it could not read is not an empty collection.
        if (list.TryGetProperty("problem", out var problem) && problem.ValueKind == JsonValueKind.String)
            return new(null, $"Nothing was saved: {problem.GetString()}");

        static string? Text(JsonNode? node, string property) =>
            node?[property] is JsonValue v && v.TryGetValue<string>(out var text) ? text : null;
        var collections = JsonNode.Parse(list.GetRawText())?["items"] as JsonArray;
        var collection = collections?.FirstOrDefault(c => Text(c, "name") == name.GetString())?.DeepClone() as JsonObject
            ?? new JsonObject { ["name"] = name.GetString() };
        if (collection["items"] is not JsonArray items) collection["items"] = items = [];
        var item = JsonObject.Create(given)!;
        var at = Enumerable.Range(0, items.Count).FirstOrDefault(i => Text(items[i], "name") == Text(item, "name"), -1);
        if (at < 0) items.Add(item);
        else
        {
            item["id"] = Text(items[at], "id") ?? "";
            if (string.IsNullOrEmpty(Text(item, "folder"))) item["folder"] = Text(items[at], "folder") ?? "";
            items[at] = item;
        }
        return Answer(await _bridge.SendRequestAsync(HttpCapabilityMethods.CollectionsSave,
            new Dictionary<string, object?>(StringComparer.Ordinal) { ["collection"] = collection }, cancellationToken).ConfigureAwait(false));
    }

    private static HttpClientProxyResult Answer(JsonRpcResponse response)
    {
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
