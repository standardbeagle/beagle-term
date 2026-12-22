using System.Text.Json;

namespace BeagleTerm.Layout;

public sealed partial class LayoutService
{
    /// <summary>
    /// Applies one window's change to a desktop's pane tab groups (<see cref="PaneTabsRules"/>) and records the
    /// result, under the layout's lock, so changes from two windows never overwrite each other. The record goes
    /// when nothing is left to say; <see cref="PaneTabsState.Seq"/> is time-based, so it still only grows.
    /// </summary>
    public PaneTabsState ChangePaneTabs(string desktopId, JsonElement change)
    {
        lock (_lock)
        {
            var id = PaneTabsRules.AttachmentId(desktopId);
            var d = _desktops.FirstOrDefault(x => x.Id == desktopId);
            if (d is null)
            {
                Load();
                d = _desktops.FirstOrDefault(x => x.Id == desktopId);
            }
            if (d is null) return new PaneTabsState(0, []);

            var (seq, stored) = ReadPaneTabs(d.Attachments.TryGetValue(id, out var row) ? row.PayloadJson : null);
            var groups = PaneTabsRules.Apply(stored, change);
            var next = Math.Max(seq + 1, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            if (groups.Count == 0)
            {
                if (row is not null) ForgetAttachment(id);
            }
            else
            {
                RecordAttachment(desktopId, id, PaneTabsRules.Kind,
                    payload: new System.Text.Json.Nodes.JsonObject { ["seq"] = next, ["groups"] = groups.DeepClone() }.ToJsonString());
            }
            return new PaneTabsState(next, groups);
        }
    }

    private static (long Seq, JsonElement? Groups) ReadPaneTabs(string? payload)
    {
        if (payload is null) return (0, null);
        try
        {
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (0, null);
            var seq = root.TryGetProperty("seq", out var s) && s.ValueKind == JsonValueKind.Number && s.TryGetInt64(out var n) ? n : 0;
            return (seq, root.TryGetProperty("groups", out var g) ? g.Clone() : null);
        }
        catch (JsonException)
        {
            return (0, null);
        }
    }
}
