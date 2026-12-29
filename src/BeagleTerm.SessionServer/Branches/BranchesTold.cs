using System.Text.Json;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Branches;

/// <summary>
/// Which leftovers the user was told of, in a file, so that a restart, or an agent that took one up and left it again, is no news. One counts
/// as the same as long as its branch is at the same commit and not on main. And which projects were looked at before, each as its key alone.
/// </summary>
internal sealed class BranchesTold(string? path)
{
    private readonly Lock _lock = new();
    private HashSet<string>? _told;

    /// <summary>The leftovers of <paramref name="now"/> the user has not heard of, which count as told from here on.</summary>
    public IReadOnlyList<string> News(ProjectBranches now)
    {
        lock (_lock)
        {
            var told = _told ??= Read();
            var before = told.Count;
            // Settled, or gone on since. What could not be read is not over.
            var still = now.NotOnMain.Select(b => Key(now.Project, b)).ToHashSet(StringComparer.Ordinal);
            if (now.Problem is null) told.RemoveWhere(k => k.StartsWith(now.Project + "\n", StringComparison.Ordinal) && !still.Contains(k));
            var news = now.Leftovers.Where(b => told.Add(Key(now.Project, b))).Select(b => b.Facts.Name).ToList();
            if (news.Count > 0 || told.Count != before) Save(told);
            return news;
        }
    }

    /// <summary>Whether what was left over in the project when it was first looked at has been seen to.</summary>
    public bool WasLookedAt(string project)
    {
        lock (_lock) return (_told ??= Read()).Contains(project);
    }

    public void LookedAt(string project)
    {
        lock (_lock)
            if ((_told ??= Read()).Add(project)) Save(_told);
    }

    /// <summary>A project has another key: what was told of it, and that it was looked at, holds for that one.</summary>
    public void MoveProject(string from, string to)
    {
        lock (_lock)
        {
            var told = _told ??= Read();
            var moving = told.Where(k => k == from || k.StartsWith(from + "\n", StringComparison.Ordinal)).ToList();
            if (moving.Count == 0) return;
            told.ExceptWith(moving);
            told.UnionWith(moving.Select(k => to + k[from.Length..]));
            Save(told);
        }
    }

    private static string Key(string project, BranchWork b) => $"{project}\n{b.Facts.Name}\n{b.Facts.Tip}";

    private HashSet<string> Read()
    {
        try
        {
            if (path is not null && File.Exists(path)) return new(JsonSerializer.Deserialize<string[]>(File.ReadAllText(path)) ?? [], StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            ServerLog.Log($"branches: what the user was told could not be read ({ex.GetType().Name}); they are told again");
        }
        return new(StringComparer.Ordinal);
    }

    private void Save(HashSet<string> told)
    {
        if (path is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            OwnerOnlyFile.WriteAllText(path + ".new", JsonSerializer.Serialize(told));
            File.Move(path + ".new", path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ServerLog.Log($"branches: what the user was told could not be saved ({ex.GetType().Name}); after a restart they are told again");
        }
    }
}
