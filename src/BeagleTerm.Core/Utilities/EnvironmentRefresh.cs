namespace BeagleTerm.Utilities;

/// <summary>
/// What a NEW child of this process must have that this process's own environment no longer says:
/// the platform seam behind "a terminal opened after the user installed a tool can find it".
///
/// <para>
/// A process's environment is fixed when it starts, and the session server is long-lived by design (it
/// outlives the GUI). On Windows, an installer that adds its directory to the user PATH writes the
/// registry and broadcasts <c>WM_SETTINGCHANGE</c>; Explorer and Windows Terminal rebuild the
/// environment for what they start next, and a daemon that does not kept handing every terminal the
/// PATH it was born with — <c>agnt run claude</c> could not find <c>claude</c>.
/// </para>
/// <para>
/// The answer is a set of CHANGES laid over the process environment by whoever builds a child's
/// environment (<c>PtyEnvironment.Build</c> for every PTY and pipes process, <c>SessionEnvironment</c>
/// for what a runspace sees and starts), never written into the process environment itself: other
/// threads are spawning from that block at the same moment, and an in-process session would see its
/// variables move under it mid-command. Callers lay the changes BELOW anything they set on purpose —
/// a session's own <c>$env:</c> values, the daemon's per-terminal variables — so a deliberate value
/// always wins.
/// </para>
/// <para>
/// <see cref="None"/> everywhere but the Windows daemon (<see cref="Install"/>): a WSL or SSH host's
/// daemon takes the user's shell PATH once at start (<see cref="UserShellEnvironment"/>), and nothing
/// on Unix announces an environment change to refresh from.
/// </para>
/// </summary>
public interface IEnvironmentRefresh
{
    /// <summary>
    /// Variable → value to lay over the process environment for a new child, a null value meaning
    /// "remove it". Empty when the child should simply inherit. Cheap: called on spawn and on a
    /// runspace's environment reads.
    /// </summary>
    IReadOnlyDictionary<string, string?> Changes();
}

/// <summary>The process-wide <see cref="IEnvironmentRefresh"/>, chosen once by the daemon for its platform.</summary>
public static class EnvironmentRefresh
{
    private sealed class NoRefresh : IEnvironmentRefresh
    {
        public IReadOnlyDictionary<string, string?> Changes() => Empty;
    }

    internal static readonly IReadOnlyDictionary<string, string?> Empty =
        new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Inherit, unchanged: every platform but Windows, every process but the daemon, and tests.</summary>
    public static IEnvironmentRefresh None { get; } = new NoRefresh();

    private static IEnvironmentRefresh s_current = None;

    /// <summary>The refresh new children are built with in this process.</summary>
    public static IEnvironmentRefresh Current => Volatile.Read(ref s_current);

    /// <summary>Set once, by the daemon at startup, before it spawns anything.</summary>
    public static void Install(IEnvironmentRefresh refresh) => Volatile.Write(ref s_current, refresh);
}

/// <summary>One value of a registry <c>Environment</c> key: its raw text, and whether it is <c>REG_EXPAND_SZ</c>.</summary>
public readonly record struct RegistryEnvironmentValue(string Value, bool Expand);

/// <summary>
/// The Machine and User <c>Environment</c> keys as read at one moment, unexpanded. Names compare
/// case-insensitively, as Windows compares them.
/// </summary>
public sealed class RegistryEnvironmentSnapshot
{
    public RegistryEnvironmentSnapshot(
        IReadOnlyDictionary<string, RegistryEnvironmentValue>? machine,
        IReadOnlyDictionary<string, RegistryEnvironmentValue>? user)
    {
        Machine = Copy(machine);
        User = Copy(user);
    }

    public IReadOnlyDictionary<string, RegistryEnvironmentValue> Machine { get; }
    public IReadOnlyDictionary<string, RegistryEnvironmentValue> User { get; }

    public bool SameAs(RegistryEnvironmentSnapshot other) =>
        ReferenceEquals(this, other) || (Same(Machine, other.Machine) && Same(User, other.User));

    private static Dictionary<string, RegistryEnvironmentValue> Copy(IReadOnlyDictionary<string, RegistryEnvironmentValue>? values)
    {
        var copy = new Dictionary<string, RegistryEnvironmentValue>(StringComparer.OrdinalIgnoreCase);
        if (values is not null)
            foreach (var (name, value) in values)
                copy[name] = value;
        return copy;
    }

    private static bool Same(IReadOnlyDictionary<string, RegistryEnvironmentValue> a, IReadOnlyDictionary<string, RegistryEnvironmentValue> b) =>
        a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var other)
            && other.Expand == kv.Value.Expand && string.Equals(other.Value, kv.Value.Value, StringComparison.Ordinal));
}

/// <summary>Reads the registry's <c>Environment</c> keys. Null when neither can be read.</summary>
public interface IRegistryEnvironmentSource
{
    RegistryEnvironmentSnapshot? Read();
}

/// <summary>
/// <see cref="IEnvironmentRefresh"/> over a registry source: the registry as the daemon started
/// (the baseline) against the registry now. Platform-neutral so it can be tested with a fake source;
/// the Windows daemon gives it the real keys and calls <see cref="Refresh"/> when they change.
/// </summary>
public sealed class RegistryEnvironmentRefresh : IEnvironmentRefresh
{
    private readonly IRegistryEnvironmentSource _source;
    private readonly Func<string, string?> _process;
    private readonly RegistryEnvironmentSnapshot _baseline;
    private RegistryEnvironmentSnapshot _current;

    /// <param name="process">This process's own variables (<see cref="Environment.GetEnvironmentVariable(string)"/>).</param>
    public RegistryEnvironmentRefresh(IRegistryEnvironmentSource source, Func<string, string?> process)
    {
        _source = source;
        _process = process;
        _baseline = source.Read() ?? new RegistryEnvironmentSnapshot(null, null);
        _current = _baseline;
    }

    /// <summary>Re-reads the registry. True when it differs from the last read. An unreadable registry keeps the last read.</summary>
    public bool Refresh()
    {
        var read = _source.Read();
        if (read is null || read.SameAs(Volatile.Read(ref _current))) return false;
        Volatile.Write(ref _current, read);
        return true;
    }

    /// <summary>
    /// Computed once per registry read and process PATH, since a runspace asks on every environment read.
    /// The PATH is the one input that moves in the daemon's life (a startup file's export); the other
    /// process values the merge consults are the session-scoped ones, fixed at logon.
    /// </summary>
    public IReadOnlyDictionary<string, string?> Changes()
    {
        var current = Volatile.Read(ref _current);
        var path = _process(RegistryEnvironmentMerge.PathName);
        var cached = Volatile.Read(ref _cache);
        if (cached is not null && ReferenceEquals(cached.Snapshot, current)
            && string.Equals(cached.ProcessPath, path, StringComparison.Ordinal))
            return cached.Changes;
        var changes = RegistryEnvironmentMerge.Changes(_baseline, current, _process);
        Volatile.Write(ref _cache, new Cached(current, path, changes));
        return changes;
    }

    private sealed record Cached(RegistryEnvironmentSnapshot Snapshot, string? ProcessPath,
        IReadOnlyDictionary<string, string?> Changes);

    private Cached? _cache;
}

/// <summary>
/// The merge rules, pure. Windows builds a logon environment as Explorer does: the Machine values,
/// then the User values over them — except <c>Path</c>, which is Machine's entries followed by User's —
/// with <c>REG_EXPAND_SZ</c> values expanded (plain values first, so an expandable one can name them).
/// What a long-lived process must take from that, without trampling what it was deliberately given:
/// <list type="bullet">
/// <item><c>Path</c>: every registry entry the process's PATH lacks is spliced in where Explorer would put
/// it (a Machine entry after the last Machine entry the PATH has, a User entry after the last registry
/// entry), and an entry that was in the registry when the daemon started and has since been removed
/// from it is dropped. Everything else in the PATH keeps its place: what the daemon put there itself,
/// what a parent or a startup file prepended.</item>
/// <item>Any other variable is refreshed only when the registry changed it since the daemon started AND the
/// process still holds the value the registry gave it then (or had none). A value the process got from
/// anywhere else — set by its parent, by the daemon, by a startup file — wins.</item>
/// <item>A variable the registry does not have is never touched: <c>USERPROFILE</c>, <c>APPDATA</c>,
/// <c>SystemRoot</c> and the rest of the session-scoped ones are not in either key.</item>
/// </list>
/// </summary>
public static class RegistryEnvironmentMerge
{
    public const string PathName = "Path";

    public static IReadOnlyDictionary<string, string?> Changes(
        RegistryEnvironmentSnapshot baseline, RegistryEnvironmentSnapshot current, Func<string, string?> process)
    {
        var changes = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var unchanged = baseline.SameAs(current);

        var now = Expanded(current, process);
        if (!unchanged)
        {
            var then = Expanded(baseline, process);
            foreach (var name in then.Keys.Union(now.Keys, StringComparer.OrdinalIgnoreCase))
            {
                if (string.Equals(name, PathName, StringComparison.OrdinalIgnoreCase)) continue;
                then.TryGetValue(name, out var before);
                now.TryGetValue(name, out var after);
                if (string.Equals(before, after, StringComparison.Ordinal)) continue;
                // The process's value is not the registry's: something gave it on purpose. Keep it.
                if (!string.Equals(process(name), before, StringComparison.Ordinal)) continue;
                changes[name] = after;
            }
        }

        // Expanded against the refreshed values, so %GOPATH%\bin follows a GOPATH that just changed.
        string? Lookup(string name) => changes.TryGetValue(name, out var v) ? v : process(name);
        var path = SplicePath(process(PathName),
            Entries(baseline.Machine, Lookup).Concat(Entries(baseline.User, Lookup)).ToList(),
            Entries(current.Machine, Lookup), Entries(current.User, Lookup));
        if (path is not null) changes[PathName] = path;

        return changes.Count == 0 ? EnvironmentRefresh.Empty : changes;
    }

    /// <summary>
    /// <paramref name="processPath"/> with the registry's entries it lacks spliced in and the entries
    /// removed from the registry since <paramref name="baselineEntries"/> taken out; null when that
    /// changes nothing.
    /// </summary>
    internal static string? SplicePath(string? processPath, IReadOnlyCollection<string> baselineEntries,
        IReadOnlyList<string> machine, IReadOnlyList<string> user)
    {
        var entries = (processPath ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries).ToList();
        var original = entries.ToList();
        var registry = new HashSet<string>(machine.Concat(user).Select(Key), StringComparer.OrdinalIgnoreCase);
        var removed = new HashSet<string>(baselineEntries.Select(Key).Where(k => !registry.Contains(k)),
            StringComparer.OrdinalIgnoreCase);
        entries.RemoveAll(e => removed.Contains(Key(e)));

        var present = new HashSet<string>(entries.Select(Key), StringComparer.OrdinalIgnoreCase);
        var machineKeys = new HashSet<string>(machine.Select(Key), StringComparer.OrdinalIgnoreCase);
        // Explorer's order is Machine then User; an entry the PATH lacks goes after the last entry of its
        // own block (or the one before it) that the PATH has, else at the front.
        var afterMachine = LastIndex(entries, machineKeys) + 1;
        foreach (var entry in machine)
        {
            if (!present.Add(Key(entry))) continue;
            entries.Insert(afterMachine++, entry);
        }
        var afterRegistry = Math.Max(afterMachine, LastIndex(entries, registry) + 1);
        foreach (var entry in user)
        {
            if (!present.Add(Key(entry))) continue;
            entries.Insert(afterRegistry++, entry);
        }

        return entries.SequenceEqual(original, StringComparer.Ordinal) ? null : string.Join(';', entries);
    }

    /// <summary>Windows <c>%NAME%</c> expansion: an unknown name is left as written, as <c>ExpandEnvironmentStrings</c> leaves it.</summary>
    public static string Expand(string value, Func<string, string?> lookup)
    {
        if (value.IndexOf('%') < 0) return value;
        var result = new System.Text.StringBuilder(value.Length);
        var i = 0;
        while (i < value.Length)
        {
            var open = value.IndexOf('%', i);
            var close = open < 0 ? -1 : value.IndexOf('%', open + 1);
            if (close < 0)
            {
                result.Append(value, i, value.Length - i);
                break;
            }
            result.Append(value, i, open - i);
            var name = value.Substring(open + 1, close - open - 1);
            // An unknown (or empty) name stays as written, both '%' included, and the scan goes on after it.
            if (name.Length > 0 && lookup(name) is { } replacement) result.Append(replacement);
            else result.Append(value, open, close - open + 1);
            i = close + 1;
        }
        return result.ToString();
    }

    /// <summary>The logon view of one snapshot, Path aside: Machine then User over it, plain values before expandable ones.</summary>
    private static Dictionary<string, string> Expanded(RegistryEnvironmentSnapshot snapshot, Func<string, string?> process)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? Lookup(string name) => values.TryGetValue(name, out var v) ? v : process(name);
        foreach (var expand in new[] { false, true })
            foreach (var scope in new[] { snapshot.Machine, snapshot.User })
                foreach (var (name, value) in scope)
                {
                    if (value.Expand != expand || string.Equals(name, PathName, StringComparison.OrdinalIgnoreCase)) continue;
                    values[name] = expand ? Expand(value.Value, Lookup) : value.Value;
                }
        return values;
    }

    private static List<string> Entries(IReadOnlyDictionary<string, RegistryEnvironmentValue> scope, Func<string, string?> lookup)
    {
        if (!scope.TryGetValue(PathName, out var path)) return [];
        var text = path.Expand ? Expand(path.Value, lookup) : path.Value;
        return text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(e => e.Length > 0).ToList();
    }

    private static int LastIndex(List<string> entries, HashSet<string> keys)
    {
        for (var i = entries.Count - 1; i >= 0; i--)
            if (keys.Contains(Key(entries[i]))) return i;
        return -1;
    }

    /// <summary>Entries compare case-insensitively and without a trailing separator, as Windows resolves them.</summary>
    private static string Key(string entry) => entry.Trim().TrimEnd('\\', '/');
}
