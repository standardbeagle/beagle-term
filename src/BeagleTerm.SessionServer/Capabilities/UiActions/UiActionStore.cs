using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.LiveUpgrade;

namespace BeagleTerm.SessionServer.Capabilities.UiActions;

/// <summary>
/// The actions this host offers, from all three sources (docs/features/ui-actions.md "Who owns an action"): a terminal's
/// own (gone with it), the user's installed ones (kept in <see cref="UiActionFiles"/>), and the bundled ones the daemon
/// registers at start. Ids are unique across the three. Every decision about whose an action is and whether it may be
/// replaced or removed is made here, under one lock; <see cref="Changed"/> is raised after it is released.
/// </summary>
internal sealed class UiActionStore
{
    private readonly object _gate = new();
    private readonly Dictionary<string, UiAction> _actions = new(StringComparer.Ordinal);
    private readonly HashSet<string> _hidden = new(StringComparer.Ordinal);
    private readonly Dictionary<string, UiAction> _bundled = new(StringComparer.Ordinal);
    private readonly UiActionFiles? _files;

    /// <summary>Switched off in Settings > Add-ons: kept, and in no menu. A hidden bundled one (<see cref="_hidden"/>) reads the same there.</summary>
    private IReadOnlySet<string> _off = new HashSet<string>();

    /// <summary>Every action, those switched off included, as Settings lists them.</summary>
    internal IReadOnlyList<(UiAction Action, bool Off)> All()
    {
        lock (_gate)
            return _actions.Values.Select(a => (a, _off.Contains(a.Id)))
                .Concat(_bundled.Values.Where(b => _hidden.Contains(b.Id)).Select(b => (b, true)))
                .OrderBy(a => a.Item1.Title, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>The ids switched off on this host; every window's menus follow.</summary>
    internal void SetOff(IReadOnlySet<string> ids)
    {
        lock (_gate)
        {
            if (_off.SetEquals(ids)) return;
            _off = ids;
        }
        Changed?.Invoke();
    }

    /// <summary>Puts a hidden bundled action back in the menus; false when its marker could not be removed.</summary>
    internal bool Show(string id)
    {
        lock (_gate)
        {
            if (!_hidden.Contains(id)) return true;
            if (_files is null || !_files.Delete(id)) return false;
            _hidden.Remove(id);
            _actions[id] = _bundled[id];
        }
        Changed?.Invoke();
        return true;
    }

    /// <summary>Raised after any change, outside the lock.</summary>
    internal Action? Changed { get; set; }

    internal UiActionStore(UiActionFiles? files, IEnumerable<UiAction>? bundled = null)
    {
        _files = files;
        foreach (var b in bundled ?? []) _bundled[b.Id] = b with { Source = UiActionRules.SourceBundled };
        var loaded = files?.Load();
        foreach (var id in loaded?.Hidden ?? new HashSet<string>())
            if (_bundled.ContainsKey(id)) _hidden.Add(id);
        foreach (var b in _bundled.Values)
            if (!_hidden.Contains(b.Id)) _actions[b.Id] = b;
        foreach (var (spec, by) in loaded?.Installed ?? [])
        {
            // A file can never shadow what BeagleTerm ships: the bundled action is what the user was given.
            if (_bundled.ContainsKey(spec.Id)) continue;
            _actions[spec.Id] = FromSpec(spec, UiActionRules.SourceInstalled, null, null, by);
        }
    }

    private static UiAction FromSpec(UiActionSpec s, string source, string? owner, string? ownerName, string? installedBy) =>
        new(s.Id, s.Title, s.Description, s.Targets, s.When, s.Command, source, owner, ownerName, installedBy);

    internal IReadOnlyList<UiAction> List()
    {
        lock (_gate)
        {
            // Bundled first, then installed, then terminals' — each by title: a stable order for every window.
            return _actions.Values.Where(a => !_off.Contains(a.Id))
                .OrderBy(a => a.Source switch { UiActionRules.SourceBundled => 0, UiActionRules.SourceInstalled => 1, _ => 2 })
                .ThenBy(a => a.Title, StringComparer.OrdinalIgnoreCase)
                .ThenBy(a => a.Id, StringComparer.Ordinal)
                .ToArray();
        }
    }

    internal UiAction? Get(string id)
    {
        lock (_gate) return _actions.GetValueOrDefault(id);
    }

    /// <summary>
    /// Adds or replaces <paramref name="spec"/> for terminal <paramref name="owner"/>; with <paramref name="install"/> it is
    /// written to disk and outlives the terminal. Null when done; else the refusal reason
    /// (<c>bundled</c>, <c>taken</c>, <c>too-many</c>, <c>store-failed</c>).
    /// </summary>
    internal string? Register(UiActionSpec spec, string owner, string? ownerName, bool install, out UiAction? action)
    {
        action = null;
        lock (_gate)
        {
            if (_bundled.ContainsKey(spec.Id)) return "bundled";
            var existing = _actions.GetValueOrDefault(spec.Id);
            if (existing is { Source: UiActionRules.SourceTerminal } && existing.OwnerProcessId != owner) return "taken";
            if (!install)
            {
                if (existing is { Source: UiActionRules.SourceInstalled }) return "taken";
                if (existing is null && !HasRoomFor(owner)) return "too-many";
                action = FromSpec(spec, UiActionRules.SourceTerminal, owner, ownerName, null);
            }
            else
            {
                var replacing = existing is { Source: UiActionRules.SourceInstalled };
                if (!replacing && _actions.Values.Count(a => a.Source == UiActionRules.SourceInstalled) >= UiActionRules.MaxInstalled)
                    return "too-many";
                if (_files is null || !_files.Save(spec, ownerName)) return "store-failed";
                action = FromSpec(spec, UiActionRules.SourceInstalled, null, null, ownerName);
            }
            _actions[spec.Id] = action;
        }
        Changed?.Invoke();
        return null;
    }

    /// <summary>
    /// Removes <paramref name="id"/> for a caller: its owner terminal for a terminal's action; the user (their local window,
    /// or their Allow to a terminal that asked: <paramref name="userApproved"/>) for an installed one (deleted) or a bundled
    /// one (hidden). Null when done; else <c>not-found</c>, <c>not-yours</c> or <c>store-failed</c>.
    /// <paramref name="hidden"/> says a bundled action was hidden.
    /// </summary>
    internal string? Remove(string id, string? callerProcessId, bool userApproved, out bool hidden)
    {
        hidden = false;
        lock (_gate)
        {
            if (!_actions.TryGetValue(id, out var a)) return "not-found";
            switch (a.Source)
            {
                case UiActionRules.SourceTerminal:
                    if (callerProcessId is null || callerProcessId != a.OwnerProcessId) return "not-yours";
                    break;
                case UiActionRules.SourceInstalled:
                    if (!userApproved) return "not-yours";
                    if (_files is null || !_files.Delete(id)) return "store-failed";
                    break;
                default:
                    if (!userApproved) return "not-yours";
                    if (_files is null || !_files.SaveHidden(id)) return "store-failed";
                    _hidden.Add(id);
                    hidden = true;
                    break;
            }
            _actions.Remove(id);
        }
        Changed?.Invoke();
        return null;
    }

    /// <summary>Whether one more action of terminal <paramref name="owner"/> is within both limits. Under the lock.</summary>
    private bool HasRoomFor(string owner) =>
        _actions.Values.Count(a => a.Source == UiActionRules.SourceTerminal && a.OwnerProcessId == owner) < UiActionRules.MaxPerTerminal
        && _actions.Values.Count(a => a.Source == UiActionRules.SourceTerminal) < UiActionRules.MaxTerminalActions;

    /// <summary>The actions <paramref name="owners"/> registered for themselves, for the daemon a live upgrade hands those terminals to.</summary>
    internal List<HandedUiAction> ExportTerminal(IReadOnlySet<string> owners)
    {
        lock (_gate)
        {
            return _actions.Values
                .Where(a => a.Source == UiActionRules.SourceTerminal && a.OwnerProcessId is { } o && owners.Contains(o))
                .Select(a => new HandedUiAction(a.OwnerProcessId!, a.OwnerName, new UiActionSpec(a.Id, a.Title, a.Description, a.Targets, a.When, a.Command)))
                .ToList();
        }
    }

    /// <summary>
    /// Takes over the terminals' actions a donor handed on. Dropped: one whose owner is not in <paramref name="owners"/> (it
    /// did not come over), one whose id is taken here (a newer build may ship it), and what is past the limits.
    /// </summary>
    internal void ImportTerminal(IEnumerable<HandedUiAction> handed, IReadOnlySet<string> owners)
    {
        var any = false;
        lock (_gate)
        {
            foreach (var h in handed)
            {
                var id = h.Spec.Id;
                if (!owners.Contains(h.OwnerProcessId) || _bundled.ContainsKey(id) || _actions.ContainsKey(id) || !HasRoomFor(h.OwnerProcessId)) continue;
                _actions[id] = FromSpec(h.Spec, UiActionRules.SourceTerminal, h.OwnerProcessId, h.OwnerName, null);
                any = true;
            }
        }
        if (any) Changed?.Invoke();
    }

    /// <summary>A terminal ended: its own actions go with it. Installed ones stay.</summary>
    internal void OwnerGone(string processId)
    {
        bool removed;
        lock (_gate)
        {
            var ids = _actions.Values
                .Where(a => a.Source == UiActionRules.SourceTerminal && a.OwnerProcessId == processId)
                .Select(a => a.Id).ToArray();
            foreach (var id in ids) _actions.Remove(id);
            removed = ids.Length > 0;
        }
        if (removed) Changed?.Invoke();
    }
}
