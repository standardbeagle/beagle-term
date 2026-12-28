using BeagleTerm.SessionServer.LiveUpgrade;

namespace BeagleTerm.SessionServer.StatusItems;

/// <summary>Where an item came from: a terminal's <c>bctl status set</c>, or a command the user configured in Settings.</summary>
internal static class StatusItemSources
{
    public const string Pushed = "pushed";
    public const string Configured = "configured";
    /// <summary>An add-on that is not running as it should (<c>Addons/AddonSupervisor</c>): the daemon's own mark.</summary>
    public const string Addon = "addon";
}

/// <summary>
/// What clicking an item does, decided here so every window does the same: <c>run</c> opens the item's <c>click</c>
/// command in a new terminal on the item's host; <c>focus</c> brings the terminal that set it forward; <c>rerun</c> runs a
/// configured item's command again now.
/// </summary>
internal static class StatusClickActions
{
    public const string Run = "run";
    public const string Focus = "focus";
    public const string Rerun = "rerun";
    /// <summary>Opens Settings > Add-ons.</summary>
    public const string Addons = "addons";
}

/// <summary>One status-bar item as this daemon holds it.</summary>
internal sealed record StatusItem(
    string Id,
    string Source,
    string? Key,
    string? Label,
    string Text,
    string? Title,
    string? Tone,
    string? Click,
    string ClickAction,
    string? OwnerProcessId,
    bool Running,
    DateTimeOffset UpdatedAt,
    long Order,
    StatusItemRich? Rich = null)
{
    public object Wire()
    {
        var wire = new Dictionary<string, object?>
        {
            ["id"] = Id,
            ["source"] = Source,
            ["key"] = Key,
            ["label"] = Label,
            ["text"] = Text,
            ["title"] = Title,
            ["tone"] = Tone,
            ["click"] = Click,
            ["clickAction"] = ClickAction,
            ["ownerProcessId"] = OwnerProcessId,
            ["running"] = Running,
            ["updatedAt"] = UpdatedAt,
        };
        if (Rich is null) new StatusItemRich(null, null, null, null, [], []).WriteInto(wire);
        else Rich.WriteInto(wire);
        return wire;
    }

    /// <summary>Same as <paramref name="other"/> in everything a window shows (a watch loop re-setting one text changes nothing).</summary>
    public bool ShowsSameAs(StatusItem other) =>
        Text == other.Text && Title == other.Title && Tone == other.Tone && Click == other.Click
        && Label == other.Label && Running == other.Running && ClickAction == other.ClickAction
        && (Rich?.Fingerprint() ?? "") == (other.Rich?.Fingerprint() ?? "");
}

/// <summary>
/// The status-bar items this host holds (docs/features/status-items.md): pushed ones, owned by the terminal process that
/// set them and gone with it, and configured ones, kept up to date by <see cref="StatusCommandRunner"/>. Bounded: a
/// terminal holds at most <see cref="MaxPerProcess"/>, the host at most <see cref="MaxPushed"/> pushed items.
/// </summary>
internal sealed class StatusItemStore
{
    public const int MaxPerProcess = 8;
    public const int MaxPushed = 64;
    private const int MaxMarkName = 20;

    private readonly object _gate = new();
    private readonly Dictionary<string, StatusItem> _items = new(StringComparer.Ordinal);
    private readonly TimeProvider _time;
    private long _order;

    public StatusItemStore(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

    /// <summary>Called after any change a window would see, outside the store's lock.</summary>
    public Action? Changed { get; set; }

    public static string PushedId(string ownerProcessId, string key) => $"p:{ownerProcessId}:{key}";
    public static string ConfiguredId(string configId) => $"c:{configId}";

    /// <summary>Why a set was refused, or null.</summary>
    public string? SetPushed(string owner, string key, string text, string? title, string? tone, string? click, out StatusItem? item,
        StatusItemRich? rich = null)
    {
        var id = PushedId(owner, key);
        bool changed;
        lock (_gate)
        {
            _items.TryGetValue(id, out var prior);
            if (prior is null && !HasRoomFor(owner)) { item = null; return "too-many"; }
            item = new StatusItem(id, StatusItemSources.Pushed, key, null, text, NullIfEmpty(title), tone, NullIfEmpty(click),
                string.IsNullOrEmpty(click) ? StatusClickActions.Focus : StatusClickActions.Run,
                owner, false, _time.GetUtcNow(), prior?.Order ?? ++_order, rich);
            changed = prior is null || !prior.ShowsSameAs(item);
            _items[id] = changed ? item : prior! with { UpdatedAt = item.UpdatedAt };
        }
        if (changed) Changed?.Invoke();
        return null;
    }

    public bool ClearPushed(string owner, string key) => Remove(PushedId(owner, key));

    /// <summary>A terminal left: every item it set goes with it.</summary>
    public bool OwnerGone(string owner)
    {
        bool any;
        lock (_gate)
        {
            var ids = _items.Values.Where(i => i.OwnerProcessId == owner).Select(i => i.Id).ToList();
            foreach (var id in ids) _items.Remove(id);
            any = ids.Count > 0;
        }
        if (any) Changed?.Invoke();
        return any;
    }

    /// <summary>The items <paramref name="owners"/> pushed, in the bar's order, for the daemon a live upgrade hands those terminals to.</summary>
    public List<HandedStatusItem> ExportPushed(IReadOnlySet<string> owners)
    {
        lock (_gate)
        {
            return _items.Values
                .Where(i => i.Source == StatusItemSources.Pushed && i.OwnerProcessId is { } o && owners.Contains(o))
                .OrderBy(i => i.Order)
                .Select(i => new HandedStatusItem(i.OwnerProcessId!, i.Key!, i.Text, i.Title, i.Tone, i.Click, i.ClickAction, i.UpdatedAt, i.Order, i.Rich))
                .ToList();
        }
    }

    /// <summary>
    /// Takes over the items a donor handed on, with the age and place they had. Dropped: one whose owner is not in
    /// <paramref name="owners"/> (it did not come over, so nothing would ever take the item off), one its program has set
    /// here already, and what is past the limits.
    /// </summary>
    public void ImportPushed(IEnumerable<HandedStatusItem> handed, IReadOnlySet<string> owners)
    {
        var any = false;
        lock (_gate)
        {
            foreach (var h in handed.OrderBy(h => h.Order))
            {
                var id = PushedId(h.OwnerProcessId, h.Key);
                if (!owners.Contains(h.OwnerProcessId) || _items.ContainsKey(id) || !HasRoomFor(h.OwnerProcessId)) continue;
                _items[id] = new StatusItem(id, StatusItemSources.Pushed, h.Key, null, h.Text, h.Title, h.Tone, h.Click, h.ClickAction,
                    h.OwnerProcessId, false, h.UpdatedAt, h.Order, h.Rich);
                _order = Math.Max(_order, h.Order);
                any = true;
            }
        }
        if (any) Changed?.Invoke();
    }

    /// <summary>Whether one more item of <paramref name="owner"/> is within both limits. Under the lock.</summary>
    private bool HasRoomFor(string owner) =>
        _items.Values.Count(i => i.OwnerProcessId == owner) < MaxPerProcess
        && _items.Values.Count(i => i.Source == StatusItemSources.Pushed) < MaxPushed;

    /// <summary>Puts a configured item; <paramref name="order"/> is its place among the configured ones.</summary>
    public void PutConfigured(StatusItem item)
    {
#if STATEWALK_SEAMS
        StatewalkSeams.At("status.item.writing");
#endif
        bool changed;
        lock (_gate)
        {
            changed = !_items.TryGetValue(item.Id, out var prior) || !prior.ShowsSameAs(item) || prior.Order != item.Order;
            _items[item.Id] = item;
        }
        if (changed) Changed?.Invoke();
    }

    /// <summary>Puts, replaces or (null <paramref name="text"/>) takes off the mark of an add-on that is not running as it should.</summary>
    public void PutAddon(string name, string? text, string? title, string? tone)
    {
        var id = "a:" + Addons.AddonRules.Key(name);
        if (text is null) { Remove(id); return; }
        // The bar cuts a long item at its end, which is the part that says what is wrong: the name gives way instead.
        var label = name.Length <= MaxMarkName ? name : name[..(MaxMarkName - 1)] + "…";
        PutConfigured(new StatusItem(id, StatusItemSources.Addon, name, label, text, StatusItemText.Title(title), tone, null,
            StatusClickActions.Addons, null, false, _time.GetUtcNow(), -1));
    }

    /// <summary>Gives a configured item a new place (the user reordered the commands); nothing else about it changes.</summary>
    public void MoveConfigured(string id, long order)
    {
        bool changed;
        lock (_gate)
        {
            changed = _items.TryGetValue(id, out var prior) && prior.Order != order;
            if (changed) _items[id] = prior! with { Order = order };
        }
        if (changed) Changed?.Invoke();
    }

    public StatusItem? Get(string id)
    {
        lock (_gate) return _items.GetValueOrDefault(id);
    }

    public bool Remove(string id)
    {
#if STATEWALK_SEAMS
        StatewalkSeams.At("status.item.writing");
#endif
        bool removed;
        lock (_gate) removed = _items.Remove(id);
        if (removed) Changed?.Invoke();
        return removed;
    }

    /// <summary>Configured items first, in their configured order; then pushed ones, in the order they first appeared.</summary>
    public IReadOnlyList<StatusItem> List()
    {
        lock (_gate)
        {
            return _items.Values
                .OrderBy(i => i.Source switch { StatusItemSources.Addon => 0, StatusItemSources.Configured => 1, _ => 2 })
                .ThenBy(i => i.Order)
                .ToList();
        }
    }

    private static string? NullIfEmpty(string? s) => string.IsNullOrEmpty(s) ? null : s;
}
