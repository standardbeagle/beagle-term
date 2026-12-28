using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Addons;

/// <summary>A client of the daemon and what was written to it.</summary>
internal sealed record Wire(ServerClient Client, MemoryStream Out);

/// <summary>Calls one handler as a client does, and reads its reply off the wire.</summary>
internal static class RpcWire
{
    public static Wire NewClient()
    {
        var output = new MemoryStream();
        var client = new ServerClient(new StreamReader(Stream.Null), new StreamWriter(output, new UTF8Encoding(false)) { AutoFlush = true });
        client.SetAuthenticated();
        return new Wire(client, output);
    }

    private static long _ids = 1000;

    public static async Task<JsonElement> CallAsync(RpcHandlerBase handler, Wire c, string method, object args)
    {
        var id = Interlocked.Increment(ref _ids);
        var request = JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(id, method, args))!;
        await handler.HandleAsync(method, c.Client, request, CancellationToken.None).WaitAsync(TestTimeouts.Hang);
        foreach (var line in Encoding.UTF8.GetString(c.Out.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var root = JsonDocument.Parse(line).RootElement;
            if (root.TryGetProperty("id", out var rid) && rid.ValueKind == JsonValueKind.Number && rid.GetInt64() == id) return root.Clone();
        }
        throw new Xunit.Sdk.XunitException($"no reply to {method}");
    }

    public static string? Reason(JsonElement reply) =>
        reply.TryGetProperty("error", out var e) && e.TryGetProperty("data", out var d) && d.TryGetProperty("reason", out var r) ? r.GetString() : null;

    public static Wire NewWindow()
    {
        var w = NewClient();
        Assert.True(w.Client.TryDeclareWindow());
        return w;
    }
}
