using System.Text.Json;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary>What the user last chose for a project when adding to the backlog. No agent: they left that to the backlog.</summary>
internal sealed record BacklogChoice(string Project, string? Agent, string Priority, DateTime At);

/// <summary>The host whose backlog the user last added to from a window of this computer, by the window's name for it.</summary>
internal sealed record BacklogHostChoice(string Host, DateTime At);

/// <summary>
/// What a window's Add form starts with: the project, agent and priority of the last item the user added on this host, per
/// project, and which host they last added to. The daemon's, not the window's, so every window, phone and tablet starts with
/// the same and it outlives reloads, restarts and updates. Only adds from a window count: what agents queue is not the
/// user's choice.
/// <para>
/// Kept in <c>backlog-choices.json</c> beside <c>backlog.db</c>, replaced whole. At most <see cref="MaxProjects"/> projects;
/// past it the oldest choice goes, logged. A file that can't be read is left as it is and set aside for this daemon's life;
/// a write that fails is logged and the choice holds in memory. Losing it costs the user a few presses, so it never refuses
/// the add it notes.
/// </para>
/// </summary>
internal sealed class BacklogChoices
{
    internal const int MaxProjects = 500;
    internal const int MaxHostChars = 512;
    private const long MaxBytes = 4 * 1024 * 1024;
    private const int Version = 1;

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private sealed record Doc(int Version, List<BacklogChoice>? Projects, BacklogHostChoice? Host);

    private readonly Lock _lock = new();
    private readonly SemaphoreSlim _writing = new(1, 1);
    private readonly string? _path;
    private readonly TimeProvider _time;
    private readonly Dictionary<string, BacklogChoice> _byProject = new(StringComparer.Ordinal);
    private BacklogHostChoice? _host;

    /// <param name="path">The file; null keeps the choices in memory (tests).</param>
    public BacklogChoices(string? path, TimeProvider? time = null)
    {
        _path = path;
        _time = time ?? TimeProvider.System;
        if (path is null || !File.Exists(path)) return;
        try
        {
            if (new FileInfo(path).Length > MaxBytes) throw new InvalidDataException($"over {MaxBytes} bytes");
            var doc = JsonSerializer.Deserialize<Doc>(SharedFile.ReadAllText(path), Json);
            if (doc is not { Version: Version }) throw new InvalidDataException($"version {doc?.Version}");
            foreach (var c in (doc.Projects ?? []).Where(c => c is { Project.Length: > 0 } && (c.Agent is null || BacklogAgents.IsValid(c.Agent)) && BacklogPriority.IsValid(c.Priority)))
                _byProject[c.Project] = c;
            _host = doc.Host is { Host.Length: > 0 } ? doc.Host : null;
        }
        catch (Exception ex)
        {
            ServerLog.Log($"backlog choices: {path} could not be read ({ex.GetType().Name}: {ex.Message}); " +
                "kept in memory for this daemon's life, the file is left as it is");
            _path = null;
        }
    }

    /// <summary>The last choices, the latest first.</summary>
    public IReadOnlyList<BacklogChoice> Projects { get { lock (_lock) return _byProject.Values.OrderByDescending(c => c.At).ToList(); } }

    public BacklogHostChoice? Host { get { lock (_lock) return _host; } }

    /// <summary>The user added an item in <paramref name="project"/>.</summary>
    public Task ChoseAsync(string project, string? agent, string priority)
    {
        lock (_lock)
        {
            _byProject[project] = new BacklogChoice(project, agent, priority, _time.GetUtcNow().UtcDateTime);
            while (_byProject.Count > MaxProjects)
            {
                var oldest = _byProject.Values.MinBy(c => c.At)!.Project;
                _byProject.Remove(oldest);
                ServerLog.Log($"backlog choices: over {MaxProjects} projects; forgot what was last chosen for {oldest}");
            }
        }
        return SaveAsync();
    }

    /// <summary>The user added to <paramref name="host"/>'s backlog from a window here.</summary>
    public Task ChoseHostAsync(string host)
    {
        lock (_lock) _host = new BacklogHostChoice(host, _time.GetUtcNow().UtcDateTime);
        return SaveAsync();
    }

    private async Task SaveAsync()
    {
        if (_path is null) return;
        await _writing.WaitAsync().ConfigureAwait(false);
        try
        {
            Doc doc;
            lock (_lock) doc = new Doc(Version, [.. _byProject.Values], _host);
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            await AtomicFile.WriteAllBytesAsync(_path, JsonSerializer.SerializeToUtf8Bytes(doc, Json)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ServerLog.Log($"backlog choices: not saved ({ex.GetType().Name}: {ex.Message}); kept in memory");
        }
        finally { _writing.Release(); }
    }
}
