using System.Text.Json;

namespace BeagleTerm.SessionServer;

/// <summary>
/// What each project does with waiting messages that look like separate work (docs/design/chat-threads.md §3.4): mark them,
/// move them, or nothing. The host's fact, so every window of it agrees; keyed by the project registry's key. A project
/// nobody chose for follows the window's setting. One small file (<see cref="ChoiceFile"/>); one that cannot be read costs the choice only.
/// </summary>
internal sealed class ThreadJudgeModes
{
    internal const string FileName = "thread-judge-modes.json";
    /// <summary>A mark on the message; the user starts the thread.</summary>
    public const string Ask = "ask";
    /// <summary>The message moves by itself, with Undo.</summary>
    public const string Auto = "auto";
    /// <summary>Nothing is judged, and nothing sent to a model.</summary>
    public const string Off = "off";

    internal const int MaxProjects = 2000;
    internal const int MaxKeyChars = 4096;

    private readonly object _lock = new();
    private readonly string? _path;
    private readonly Action<string>? _log;
    private readonly ChoiceFile _file;
    /// <summary>Never changed, only replaced: a chat's output reads it, and must not wait for the file being written.</summary>
    private volatile Dictionary<string, string>? _modes;

    public ThreadJudgeModes(string? path, Action<string>? log = null, UnsavedChoices? unsaved = null)
    {
        (_path, _log) = (path, log);
        _file = new ChoiceFile(path, "what a project does with messages that look like separate work", () => JsonSerializer.SerializeToUtf8Bytes(_modes ?? []), unsaved);
    }

    public static bool IsMode(string? mode) => mode is Ask or Auto or Off;

    /// <summary>The project's own choice, else <paramref name="fallback"/>, else <see cref="Ask"/>.</summary>
    public string Get(string? projectKey, string? fallback)
    {
        if (projectKey is not null && (_modes ?? LoadOnce()).TryGetValue(projectKey, out var mode) && IsMode(mode)) return mode;
        return IsMode(fallback) ? fallback! : Ask;
    }

    /// <summary>Remembers the choice. False when there is no project to remember it for, or no room for another.</summary>
    public bool Set(string? projectKey, string mode)
    {
        if (string.IsNullOrEmpty(projectKey) || projectKey.Length > MaxKeyChars || !IsMode(mode)) return false;
        lock (_lock)
        {
            var modes = new Dictionary<string, string>(Load());
            if (modes.Count >= MaxProjects && !modes.ContainsKey(projectKey)) return false;
            modes[projectKey] = mode;
            _modes = modes;
        }
        _file.Save();
        return true;
    }

    /// <summary>A project has another key now: its choice holds there too, unless that has one. Chats that are open still ask by the old key.</summary>
    public void MoveProject(string from, string to)
    {
        var modes = _modes ?? LoadOnce();
        if (modes.TryGetValue(from, out var mode) && !modes.ContainsKey(to)) Set(to, mode);
    }

    private Dictionary<string, string> LoadOnce()
    {
        lock (_lock) return Load();
    }

    private Dictionary<string, string> Load()
    {
        if (_modes is not null) return _modes;
        try
        {
            // Read as empty over a file held for a moment, the next choice would write the others away.
            if (_path is not null && File.Exists(_path))
                _modes = JsonSerializer.Deserialize<Dictionary<string, string>>(SharedFile.ReadAllText(_path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _log?.Invoke($"thread judge: choices not read ({ex.GetType().Name})");
        }
        return _modes ??= [];
    }
}
