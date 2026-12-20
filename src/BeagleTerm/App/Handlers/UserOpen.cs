using System.Text.Json;
using BeagleTerm.Pty.Transport;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// The fact a request carries when it is the user's own act of opening something on a host:
/// <c>userOpened: { seenDisconnects: [id, …] }</c>, the disconnects the window had heard of when they pressed it. A
/// request nobody pressed (a tab's rebind, a restore, a retry, a listing) carries none. What the fact is worth is the
/// connection manager's decision (<see cref="ISessionBridgeManager.OpenedByUser"/>).
/// </summary>
internal static class UserOpen
{
    internal const string Field = "userOpened";
    internal const int MaxSeen = 128;
    internal const int MaxIdLength = 64;

    /// <summary>The disconnects the request's window had heard of; null when nobody pressed the request.</summary>
    public static IReadOnlyCollection<string>? SeenBy(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object || !payload.TryGetProperty(Field, out var opened)
            || opened.ValueKind != JsonValueKind.Object || !opened.TryGetProperty("seenDisconnects", out var ids)
            || ids.ValueKind != JsonValueKind.Array || ids.GetArrayLength() > MaxSeen)
            return null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var el in ids.EnumerateArray())
            if (IsId(el)) seen.Add(el.GetString()!);
        return seen;
    }

    public static bool IsId(JsonElement el)
        => el.ValueKind == JsonValueKind.String && el.GetString() is { Length: > 0 and <= MaxIdLength };

    /// <summary>Hands the request's fact, if it carries one, to the manager of the host it opens something on.</summary>
    public static void Tell(JsonElement payload, ISessionBridgeManager? manager, string? connectionKey)
    {
        if (manager is not null && connectionKey is not null && SeenBy(payload) is { } seen)
            manager.OpenedByUser(connectionKey, seen);
    }
}
