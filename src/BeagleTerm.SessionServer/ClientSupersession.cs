using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The rule behind <c>client.supersede</c> (see <c>SessionServer.HandleClientSupersede</c>): which of
/// the connections a window names are ended. Only a window may ask; a named connection is ended only
/// if it is a window of the SAME origin that is still up — never a terminal's or an agent's, never
/// across local/remote. Ending one is <see cref="ServerClient.Supersede"/>: its transport is treated
/// as dead, and the ordinary disconnect cleanup releases (never closes) what it held.
/// </summary>
internal static class ClientSupersession
{
    /// <summary>The most earlier connections one request may name.</summary>
    internal const int MaxPerRequest = 8;

    /// <summary>Ends what <paramref name="caller"/> may end of the ids it named; returns those ended.</summary>
    public static List<string> Apply(ServerClient caller, JsonRpcRequest request,
        ConcurrentDictionary<string, ServerClient> clients)
    {
        var superseded = new List<string>();
        if (!caller.IsWindow) return superseded;
        if (request.GetParam("clientIds") is not { ValueKind: JsonValueKind.Array } ids) return superseded;
        foreach (var el in ids.EnumerateArray().Take(MaxPerRequest))
        {
            if (el.ValueKind != JsonValueKind.String || el.GetString() is not { Length: > 0 } id) continue;
            if (id == caller.Id || !clients.TryGetValue(id, out var earlier)) continue;
            if (!earlier.IsWindow || earlier.WindowOrigin != caller.WindowOrigin || earlier.IsFaulted) continue;
            earlier.Supersede();
            superseded.Add(id);
            ServerLog.Log($"client.supersede: {Short(caller.Id)} ended its earlier connection {Short(id)}; what it held is released");
        }
        return superseded;
    }

    private static string Short(string id) => id[..Math.Min(8, id.Length)];
}
