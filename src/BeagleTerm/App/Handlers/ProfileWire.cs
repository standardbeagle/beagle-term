using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Store;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// A connection profile as the frontend receives it: the stored fields plus the
/// <c>connectionKey</c> its connection is reported under.
/// </summary>
/// <remarks>
/// The key is <see cref="TransportConfigProfileFactory.FromProfile"/> → <see cref="TransportConfig.ConnectionKey"/>,
/// the same pair the connect uses. The page used to rebuild it (<c>connectionKeyFromProfile</c>) and,
/// because it could not know the account a user-less SSH profile connects as, fell back to matching
/// any key that ended in <c>@host:port</c> — which picked another user's connection to the same host,
/// and missed an imported profile entirely (its key is the alias, not the HostName the page used).
/// Absent for a profile with no session server (local, docker) or one the factory cannot build.
/// </remarks>
internal static class ProfileWire
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public static string? ConnectionKeyOf(ConnectionProfile profile)
    {
        try { return TransportConfigProfileFactory.FromProfile(profile)?.ConnectionKey; }
        catch (ArgumentException) { return null; }
    }

    public static JsonObject Of(ConnectionProfile profile)
    {
        var node = JsonSerializer.SerializeToNode(profile, Json)!.AsObject();
        TransportConfig? config;
        try { config = TransportConfigProfileFactory.FromProfile(profile); }
        catch (ArgumentException) { config = null; }
        if (config?.ConnectionKey is { } key) node["connectionKey"] = key;
        // What a desktop on the profile's host is opened by (a pinned profile's "New desktop"): the
        // connect's own URI, never one the page spells.
        if (config?.ConnectionKey is not null && config.Uri is { } uri) node["uri"] = uri;
        return node;
    }

    /// <summary>The <c>profile:list:result</c> fields: every profile, and the same grouped by transport kind.</summary>
    public static Dictionary<string, object?> ListFields(IReadOnlyList<ConnectionProfile> profiles)
    {
        var wire = profiles.Select(p => (Kind: p.TransportKind, Node: Of(p))).ToList();
        return new Dictionary<string, object?>
        {
            ["profiles"] = wire.Select(w => w.Node).ToList(),
            ["grouped"] = wire
                .GroupBy(w => w.Kind, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Select(w => w.Node.DeepClone()).ToList()),
        };
    }
}
