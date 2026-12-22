using System.Text.Json;
using System.Text.Json.Nodes;

namespace BeagleTerm.Layout;

/// <summary>
/// The pane tab groups of one desktop (model <c>pane-tabs</c>): which tab each pane shows, which panels it has
/// seen, and which processes are folded into it. The desktop's owner applies each window's change to what it
/// holds, so two windows never overwrite each other; the window keeps the same rules for its optimistic copy
/// (utils/pane-tabs.ts). Both are held to tests/fixtures/pane-tabs-vectors.json.
/// </summary>
public static class PaneTabsRules
{
    public const string Kind = "pane-tabs";
    public const string CliTab = "cli";
    private const int MaxKnown = 64;
    private const int MaxGroups = 64;
    private const int MaxFolded = 16;
    private const int MaxKeyChars = 1024;

    private sealed record Group(string Active, IReadOnlyList<string> Known, IReadOnlyList<string> Procs)
    {
        public static readonly Group Empty = new(CliTab, [], []);
        public bool IsEmpty => Active == CliTab && Known.Count == 0 && Procs.Count == 0;
        public bool Same(Group o) => Active == o.Active && Known.SequenceEqual(o.Known) && Procs.SequenceEqual(o.Procs);
    }

    public static string AttachmentId(string desktopId) => $"{Kind}:{desktopId}";

    /// <summary>
    /// <paramref name="groups"/> (the stored <c>{host: {active, known, procs?}}</c> object) with one change applied.
    /// Anything unreadable, stored or asked, changes nothing.
    /// </summary>
    public static JsonObject Apply(JsonElement? groups, JsonElement change)
    {
        // Oldest written first: the bound lets the first go.
        var all = Read(groups);
        var type = Str(change, "type");
        var host = Str(change, "host");
        var key = Str(change, "key");
        var processId = Str(change, "processId");

        void Update(string h, Func<Group, Group> update)
        {
            var i = all.FindIndex(g => g.Host == h);
            var prior = i < 0 ? Group.Empty : all[i].Group;
            var next = update(prior);
            if (next.Same(prior)) return;
            if (i >= 0) all.RemoveAt(i);
            if (!next.IsEmpty) all.Add((h, next));
            if (all.Count > MaxGroups) all.RemoveRange(0, all.Count - MaxGroups);
        }

        switch (type)
        {
            case "see" when host is not null:
                var present = Strings(change, "keys").Where(IsKey).Take(MaxKnown).ToList();
                Update(host, g =>
                {
                    var fresh = present.Where(k => k != CliTab && !g.Known.Contains(k)).Distinct().ToList();
                    return fresh.Count == 0 ? g : g with { Active = fresh[^1], Known = Last(g.Known.Concat(fresh), MaxKnown) };
                });
                break;
            case "select" when host is not null && key is not null && IsKey(key):
                Update(host, g => g.Active == key ? g : g with
                {
                    Active = key,
                    Known = key == CliTab || g.Known.Contains(key) ? g.Known : Last(g.Known.Append(key), MaxKnown),
                });
                break;
            case "forget" when host is not null && key is not null:
                Update(host, g => Forget(g, key));
                break;
            case "forgetKey" when key is not null:
                foreach (var h in all.Select(g => g.Host).ToList()) Update(h, g => Forget(g, key));
                break;
            case "fold" when host is not null && processId is not null && host != processId:
                var select = change.TryGetProperty("select", out var s) && s.ValueKind == JsonValueKind.True;
                foreach (var h in all.Where(g => g.Host != host).Select(g => g.Host).ToList())
                    Update(h, g => Unfold(g, processId));
                Update(host, g =>
                {
                    var tab = ProcessKey(processId);
                    return g with
                    {
                        Active = select ? tab : g.Active,
                        Known = g.Known.Contains(tab) ? g.Known : Last(g.Known.Append(tab), MaxKnown),
                        Procs = g.Procs.Contains(processId) ? g.Procs : Last(g.Procs.Append(processId), MaxFolded),
                    };
                });
                break;
            case "unfold" when processId is not null:
            case "drop" when processId is not null:
                foreach (var h in all.Select(g => g.Host).ToList()) Update(h, g => Unfold(g, processId!));
                if (type == "drop") Update(processId!, _ => Group.Empty);
                break;
        }
        return Write(all);
    }

    private static Group Forget(Group g, string key) =>
        !g.Known.Contains(key) && g.Active != key ? g
            : g with { Active = g.Active == key ? CliTab : g.Active, Known = g.Known.Where(k => k != key).ToList() };

    private static Group Unfold(Group g, string processId) =>
        !g.Procs.Contains(processId) ? g
            : Forget(g, ProcessKey(processId)) with { Procs = g.Procs.Where(p => p != processId).ToList() };

    private static string ProcessKey(string processId) => "process:" + Uri.EscapeDataString(processId);

    private static bool IsKey(string key)
    {
        if (key == CliTab) return true;
        if (key.Length > MaxKeyChars) return false;
        var parts = key.Split(':');
        return parts[0] switch
        {
            "surface" => parts.Length == 3 && parts[1].Length > 0 && parts[2].Length > 0,
            "widget" or "process" => parts.Length == 2 && parts[1].Length > 0,
            _ => false,
        };
    }

    private static IReadOnlyList<string> Last(IEnumerable<string> items, int max) => items.TakeLast(max).ToList();

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            && v.GetString() is { Length: > 0 and <= MaxKeyChars } s ? s : null;

    private static IEnumerable<string> Strings(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).Where(x => x.Length > 0)
            : [];

    private static List<(string Host, Group Group)> Read(JsonElement? groups)
    {
        var all = new List<(string, Group)>();
        if (groups is not { ValueKind: JsonValueKind.Object } o) return all;
        foreach (var p in o.EnumerateObject())
        {
            if (p.Value.ValueKind != JsonValueKind.Object) continue;
            var active = Str(p.Value, "active") is { } a && IsKey(a) ? a : CliTab;
            var group = new Group(active,
                Last(Strings(p.Value, "known").Where(k => k != CliTab && IsKey(k)), MaxKnown),
                Last(Strings(p.Value, "procs").Distinct(), MaxFolded));
            if (p.Name.Length > 0 && !group.IsEmpty) all.Add((p.Name, group));
        }
        if (all.Count > MaxGroups) all.RemoveRange(0, all.Count - MaxGroups);
        return all;
    }

    private static JsonObject Write(List<(string Host, Group Group)> all)
    {
        var o = new JsonObject();
        foreach (var (host, g) in all)
        {
            var group = new JsonObject { ["active"] = g.Active, ["known"] = Array(g.Known) };
            if (g.Procs.Count > 0) group["procs"] = Array(g.Procs);
            o[host] = group;
        }
        return o;
    }

    private static JsonArray Array(IReadOnlyList<string> items) => new(items.Select(i => (JsonNode?)JsonValue.Create(i)).ToArray());
}

/// <summary>A desktop's tab groups after a change: <paramref name="Seq"/> only grows, so a window keeps the newest it heard.</summary>
public sealed record PaneTabsState(long Seq, JsonObject Groups);
