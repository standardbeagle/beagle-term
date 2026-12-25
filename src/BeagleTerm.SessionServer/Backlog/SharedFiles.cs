namespace BeagleTerm.SessionServer.Backlog;

/// <summary>
/// A file nearly every change touches and nobody plans around: a lock file, a changelog, generated pages. Two items that
/// both change it still go side by side. <paramref name="Merge"/> says how the changes are brought together, and is told to
/// every agent that works in the project.
/// </summary>
/// <param name="Path">A file name (that file in any folder), a folder at the repository's root, or a path from the repository's root to a file or folder.</param>
internal sealed record SharedPath(string Path, string Merge);

/// <summary>A project's shared files: the usual ones, and those the user named for it.</summary>
internal sealed class SharedFiles(IEnumerable<SharedPath> files)
{
    private const string MakeAgain = "Take main's version, then run the package manager again to write it. Never merge it by hand.";
    private const string KeepBoth = "Keep both entries.";

    /// <summary>Known by name alone. A project's generated files are its own to name.</summary>
    public static readonly IReadOnlyList<SharedPath> Usual =
    [
        .. new[] { "package-lock.json", "pnpm-lock.yaml", "yarn.lock", "packages.lock.json", "Cargo.lock", "go.sum", "poetry.lock", "uv.lock", "Gemfile.lock", "composer.lock" }
            .Select(n => new SharedPath(n, MakeAgain)),
        new("CHANGELOG.md", KeepBoth),
    ];

    /// <summary>A project's own entry for a path takes the place of the usual one.</summary>
    public static SharedFiles For(IReadOnlyList<SharedPath> own) =>
        new([.. own, .. Usual.Where(u => !own.Any(o => string.Equals(o.Path, u.Path, StringComparison.OrdinalIgnoreCase)))]);

    public IReadOnlyList<SharedPath> All { get; } = files.ToList();

    /// <summary>The entry that covers <paramref name="path"/>. A folder that merely holds a shared file is not shared.</summary>
    public SharedPath? Of(string path) => All.FirstOrDefault(f => f.Path.Contains('/')
        ? path.Length >= f.Path.TrimEnd('/').Length && WorkArea.Meets(f.Path.TrimEnd('/'), path)
        : string.Equals(path[(path.LastIndexOf('/') + 1)..], f.Path, StringComparison.OrdinalIgnoreCase)
          || path.StartsWith(f.Path + '/', StringComparison.OrdinalIgnoreCase));

    public IEnumerable<string> Without(IEnumerable<string> paths) => paths.Where(p => Of(p) is null);
}
