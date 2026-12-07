using System.Management.Automation;

namespace BeagleTerm.PowerShell;

/// <summary>
/// The live objects behind the rows of the last few commands, by row id (<c>ObjectData.Id</c>), so a row the user
/// selects in a grid can become <c>$sel</c> — the real process, file or service, not a copy of its cells — and a
/// cell edit can name the object it changes.
///
/// <para>
/// Bounded by COUNT, per command and in all: references keep their objects alive, and a
/// <c>Get-ChildItem -Recurse</c> of a million files must not pin a million <c>FileInfo</c>s for a selection nobody
/// makes. Rows past the per-command cap are not retained, and a row of a command that has aged out answers as
/// missing; the caller says so instead of selecting less than the user picked.
/// </para>
/// </summary>
public sealed class ResultObjectIndex
{
    public const int DefaultPerCommand = 5_000;
    public const int DefaultCommands = 4;

    private readonly int _perCommand;
    private readonly int _commands;
    private readonly object _lock = new();
    private readonly LinkedList<Dictionary<string, PSObject>> _generations = new();

    public ResultObjectIndex(int perCommand = DefaultPerCommand, int commands = DefaultCommands)
    {
        if (perCommand <= 0) throw new ArgumentOutOfRangeException(nameof(perCommand));
        if (commands <= 0) throw new ArgumentOutOfRangeException(nameof(commands));
        _perCommand = perCommand;
        _commands = commands;
    }

    // The next Add starts a new generation: one is made only when a command HAS rows, so a command with none
    // (a cd, an assignment) never ages out the last result the user might still select from.
    private bool _newCommand = true;

    /// <summary>Marks the start of a command; its first row opens its generation.</summary>
    public void BeginCommand()
    {
        lock (_lock) _newCommand = true;
    }

    /// <summary>Retains <paramref name="obj"/> under <paramref name="rowId"/> in the current command, if it has room.</summary>
    public void Add(string rowId, PSObject obj)
    {
        lock (_lock)
        {
            if (_newCommand || _generations.First is null)
            {
                _newCommand = false;
                _generations.AddFirst(new Dictionary<string, PSObject>(StringComparer.Ordinal));
                while (_generations.Count > _commands) _generations.RemoveLast();
            }
            var current = _generations.First!.Value;
            if (current.Count < _perCommand) current.TryAdd(rowId, obj);
        }
    }

    public bool TryGet(string rowId, out PSObject obj)
    {
        lock (_lock)
        {
            foreach (var generation in _generations)
                if (generation.TryGetValue(rowId, out obj!)) return true;
        }
        obj = null!;
        return false;
    }

    /// <summary>The objects for <paramref name="rowIds"/>, in order, and the ids no longer retained.</summary>
    public (List<PSObject> Found, List<string> Missing) Resolve(IEnumerable<string> rowIds)
    {
        var found = new List<PSObject>();
        var missing = new List<string>();
        foreach (var id in rowIds)
        {
            if (TryGet(id, out var obj)) found.Add(obj);
            else missing.Add(id);
        }
        return (found, missing);
    }

    public int Count
    {
        get { lock (_lock) return _generations.Sum(g => g.Count); }
    }
}
