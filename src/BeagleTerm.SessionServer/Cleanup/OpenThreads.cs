using System.Text.Json;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.SessionServer.Capabilities.ClaudeAccounts;
using BeagleTerm.SessionServer.Conversations;

namespace BeagleTerm.SessionServer.Cleanup;

/// <summary>It is not known which threads somebody uses, so each may be one. The message says why, for a person.</summary>
internal sealed class ThreadsUnknownException(string why, Exception? inner = null) : Exception(why, inner);

/// <summary>The Claude threads somebody uses or can take up where a panel stands: by their ids, and whole project folders where one does not say which it is.</summary>
internal sealed class ThreadsInUse
{
    /// <summary>Claude Code shortens the name of a long folder, and the beginning stays.</summary>
    private const int FolderName = 200;

    public HashSet<string> Ids { get; } = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _folders = new(StringComparer.Ordinal);

    public bool HasId(IEnumerable<string> ids) => ids.Any(Ids.Contains);
    public bool HasFolder(string projectFolder) => _folders.Contains(Cut(projectFolder));

    public void AddFolder(string cwd)
    {
        _folders.Add(Cut(ClaudeSessionDirectory.Encode(cwd)));
        _folders.Add(Cut(ClaudeSessionDirectory.Encode(RepoPaths.RealPath(cwd))));
    }

    /// <summary>A thread by its id, or by the folder it runs in.</summary>
    public void Add(IReadOnlyCollection<string> ids, params IEnumerable<string?> cwds)
    {
        var folders = cwds.Where(c => !string.IsNullOrEmpty(c)).ToList();
        if (ids.Count == 0 && folders.Count == 0) throw new ThreadsUnknownException("a record names neither its thread nor its folder");
        Ids.UnionWith(ids);
        if (ids.Count == 0) foreach (var folder in folders) AddFolder(folder!);
    }

    private static string Cut(string name) => name.Length > FolderName ? name[..FolderName] : name;
}

/// <summary>Where one instance of BeagleTerm on this host keeps its records.</summary>
internal sealed record RecordsPlace(string Data, string? Transcripts);

/// <summary>A folder that holds transcripts.</summary>
/// <param name="Path">Its real path: the one its transcripts are judged, kept and put back by.</param>
/// <param name="OtherPaths">The real paths that lead to the same folder: where it is mounted for the other accounts.</param>
internal sealed record ProjectsFolder(string Path, IReadOnlyList<string> OtherPaths);

/// <summary>
/// Finds the threads in use (<see cref="ThreadsInUse"/>) from what runs, from Claude Code's session files, and from what BeagleTerm
/// keeps on disk of its panels: a thread whose process is gone is still in use while its chat or terminal stands in a window or can be
/// brought back. Of every instance on this host, since each can show the same threads. What is unknown here is
/// <see cref="ThreadsUnknownException"/>, never "not in use".
/// </summary>
/// <param name="identify">What a folder is; null when nothing is there. A test names another.</param>
internal sealed class OpenThreads(Func<IReadOnlyList<RecordsPlace>> places, Func<IReadOnlyList<string>> configFolders, Func<string, FileIdentity?>? identify = null)
{
    private readonly Func<string, FileIdentity?> _identify = identify ?? (static path => FileFacts.Of(path, follow: true)?.Identity);
    private readonly PanelRecords _records = new();

    /// <summary>Of every instance on this host (<see cref="PanelRecords.PlacesOfThisHost"/>).</summary>
    public static OpenThreads OfThisHost() => new(PanelRecords.PlacesOfThisHost,
        () => [.. ClaudeHost.Folders(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), []).Select(f => f.Dir)]);

    /// <summary>The config folders of Claude Code on this host.</summary>
    public IReadOnlyList<string> ConfigFolders => configFolders();

    /// <summary>
    /// The folders that hold their transcripts, each once: the folders of several accounts may lead to one place, by a link or a mount, and a
    /// transcript must not be judged, kept or put back by one of its names alone. The real path tells links apart, a mount's is its own. Of
    /// several the first counts, and the default folder is the first.
    /// </summary>
    public IReadOnlyList<ProjectsFolder> ProjectsFolders =>
        [.. ConfigFolders.Select(ClaudeSessionDirectory.ProjectsRootIn).Where(Directory.Exists).Select(RepoPaths.RealPath).Distinct(StringComparer.Ordinal)
            .GroupBy(WhatIs).Select(same => new ProjectsFolder(same.First(), [.. same.Skip(1)]))];

    /// <summary>One that can't be told is taken for a folder of its own.</summary>
    private object WhatIs(string path)
    {
        try { return _identify(path) is { } it ? it : path; }
        catch (IOException) { return path; }
    }

    /// <summary>The <see cref="ProjectsFolders"/> by their paths.</summary>
    public IReadOnlyList<string> ProjectRoots => [.. ProjectsFolders.Select(f => f.Path)];

    /// <summary>The Claude processes, with the thread each one's session file says it has now.</summary>
    public static IReadOnlyList<ClaudeProcess> Named(IReadOnlyList<ClaudeProcess> processes, IReadOnlyList<(int Pid, string Id)> sessions) =>
        [.. processes.Select(p => sessions.Where(s => s.Pid == p.Pid).Select(s => s.Id).ToList() is { Count: > 0 } ids ? p with { Ids = [.. p.Ids, .. ids], Named = true } : p)];

    /// <summary>Claude Code's session files: each running one, and each that ended without signing off.</summary>
    /// <exception cref="ThreadsUnknownException"/>
    public IReadOnlyList<(int Pid, string Id)> Sessions()
    {
        var found = new List<(int, string)>();
        foreach (var folder in ConfigFolders.Select(f => Path.Combine(f, "sessions")).Where(Directory.Exists))
            foreach (var file in Directory.EnumerateFiles(folder, "*.json"))
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllBytes(file));
                    found.Add((doc.RootElement.GetProperty("pid").GetInt32(), doc.RootElement.GetProperty("sessionId").GetString()!));
                }
                catch (FileNotFoundException) { }
                catch (Exception ex) when (PanelRecords.IsUnreadable(ex)) { throw new ThreadsUnknownException("a session file of Claude Code can't be read", ex); }
        return found;
    }

    /// <exception cref="ThreadsUnknownException"/>
    public ThreadsInUse Read(IReadOnlyList<ClaudeProcess> processes)
    {
        var sessions = Sessions();
        var use = new ThreadsInUse();
        use.Ids.UnionWith(sessions.Select(s => s.Id));
        foreach (var p in Named(processes, sessions))
        {
            use.Ids.UnionWith(p.Ids);
            if (!p.Named && p.Cwd is { } cwd) use.AddFolder(cwd);
        }
        foreach (var record in places().SelectMany(p => _records.Read(p)).Where(r => r.MayBeClaude)) use.Add(record.Ids, record.Folders);
        return use;
    }
}
