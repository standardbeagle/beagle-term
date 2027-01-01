using System.ComponentModel;
using BeagleTerm.SessionServer.Branches;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// <c>file.complete {cwd, query}</c> → <c>{files, truncated}</c>: the files under an agent's folder that a half-typed name can
/// mean, best first, relative to the folder and with <c>/</c> on every host. In a repository they are what git sees there:
/// tracked, or new and not ignored. Elsewhere the folder is walked, within bounds. Names only, never contents.
/// </summary>
internal sealed partial class FileRpcHandler
{
    internal const string CompleteMethod = "file.complete";
    internal const int MaxCompletions = 20;
    internal const int MaxCompleteQueryChars = 512;
    /// <summary>What a walk outside git looks at before it stops and says so.</summary>
    internal const int MaxWalkedEntries = 20_000;
    private static readonly TimeSpan MaxWalkTime = TimeSpan.FromSeconds(2);
    /// <summary>One word typed is several questions: they read the folder once, and wait for the same reading.</summary>
    private static readonly TimeSpan ListingKept = TimeSpan.FromSeconds(10);
    private const int MaxListingsKept = 4;

    internal const string NoSuchFolderMessage = "The folder is not there";
    internal const string GitListMessage = "Git could not list the files";

    internal sealed record FileListing(IReadOnlyList<string> Files, bool Truncated);
    private sealed class FolderReading(Func<Task<FileListing?>> read)
    {
        private long _doneAt;
        public Task<FileListing?> Listing { get; private set; } = Task.FromResult<FileListing?>(null);
        public long AskedAt { get; } = Environment.TickCount64;

        public FolderReading Start()
        {
            Listing = Task.Run(async () =>
            {
                try { return await read().ConfigureAwait(false); }
                finally { Volatile.Write(ref _doneAt, Environment.TickCount64); }
            });
            return this;
        }

        /// <summary>Still being read, or read a moment ago. A reading that failed is tried again.</summary>
        public bool Serves => !Listing.IsCompleted || (Listing.IsCompletedSuccessfully && Listing.Result is not null
            && Environment.TickCount64 - Volatile.Read(ref _doneAt) < ListingKept.TotalMilliseconds);
    }

    /// <summary>Guarded by itself; the readings run outside the lock.</summary>
    private readonly Dictionary<string, FolderReading> _listings = new(StringComparer.Ordinal);

    private async Task HandleFileComplete(ServerClient client, JsonRpcRequest request, CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;
        var cwd = request.GetStringParam("cwd");
        var query = request.GetStringParam("query") ?? "";
        if (string.IsNullOrEmpty(cwd) || !Path.IsPathFullyQualified(cwd) || query.Length > MaxCompleteQueryChars)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, "file.complete requires an absolute 'cwd' and a short 'query'", cancellationToken);
            return;
        }
        try
        {
            var root = Path.GetFullPath(cwd);
            if (!Directory.Exists(root))
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, NoSuchFolderMessage, cancellationToken);
                return;
            }
            if (await ListingOf(root, () => ReadListingAsync(root, CancellationToken.None)).WaitAsync(cancellationToken).ConfigureAwait(false) is not { } listing)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError, GitListMessage, cancellationToken);
                return;
            }
            // Git still names a tracked file that was deleted; the few that are shown are looked at.
            var files = Rank(listing.Files, query).Where(f => File.Exists(Path.Combine(root, f))).Take(MaxCompletions).ToArray();
            await client.WriteResponseAsync(request.Id, new { files, truncated = listing.Truncated }, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, CompleteMethod, ex, cancellationToken);
        }
    }

    /// <summary>
    /// The folder's files, from the reading that runs or has just ended, else from a new one. A caller who gives up leaves the
    /// reading to the others: it ends by itself, within git's time limit or the walk's.
    /// </summary>
    internal Task<FileListing?> ListingOf(string root, Func<Task<FileListing?>> read)
    {
        lock (_listings)
        {
            if (_listings.TryGetValue(root, out var reading) && reading.Serves) return reading.Listing;
            _listings.Remove(root);
            foreach (var old in _listings.Where(l => l.Value.Listing.IsCompleted).OrderByDescending(l => l.Value.AskedAt)
                         .Skip(MaxListingsKept - 1).Select(l => l.Key).ToArray()) _listings.Remove(old);
            return (_listings[root] = new FolderReading(read).Start()).Listing;
        }
    }

    /// <summary>Null when the folder is in a repository and git gives no answer: a walk would name what git ignores.</summary>
    private static async Task<FileListing?> ReadListingAsync(string root, CancellationToken ct)
    {
        if (RepositoryGit.PlaceOf(root) is null) return Walk(root, ct);
        try
        {
            var listed = await RepositoryGit.ReadAsync(root, ["ls-files", "--cached", "--others", "--exclude-standard", "-z"], ct).ConfigureAwait(false);
            if (listed.TimedOut || (listed.ExitCode != 0 && !listed.Truncated)) return null;
            // Cut at the output limit, the last name may be half a name.
            var names = listed.Truncated ? listed.Stdout[..(listed.Stdout.LastIndexOf('\0') + 1)] : listed.Stdout;
            return new FileListing([.. names.Split('\0', StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal)], listed.Truncated);
        }
        catch (Win32Exception) { return null; }
    }

    /// <summary>Nearest folders first, so that what a bound leaves out is the deepest. Links are not followed.</summary>
    internal static FileListing Walk(string root, CancellationToken ct, int maxEntries = MaxWalkedEntries)
    {
        var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System };
        var until = Environment.TickCount64 + (long)MaxWalkTime.TotalMilliseconds;
        var files = new List<string>();
        var folders = new Queue<string>([root]);
        var seen = 0;
        while (folders.TryDequeue(out var folder))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos("*", options))
                {
                    if (++seen > maxEntries || Environment.TickCount64 > until) return new FileListing(files, true);
                    if (entry is DirectoryInfo)
                    {
                        // Caches, settings and packages of programs: nobody means one of these by a word.
                        if (!entry.Name.StartsWith('.') && entry.Name != "node_modules") folders.Enqueue(entry.FullName);
                    }
                    else files.Add(Path.GetRelativePath(root, entry.FullName).Replace(Path.DirectorySeparatorChar, '/'));
                }
            }
            catch (IOException) { } // gone while it was walked
        }
        return new FileListing(files, false);
    }

    /// <summary>
    /// The files <paramref name="query"/> can mean: names that start with it, then names and paths that have it in them, then
    /// paths that have its letters in that order. Shorter paths first.
    /// </summary>
    internal static IEnumerable<string> Rank(IEnumerable<string> files, string query)
    {
        query = query.Replace('\\', '/');
        if (query.StartsWith("./", StringComparison.Ordinal)) query = query[2..];
        return files.Select(f => (File: f, Class: ClassOf(f, query))).Where(f => f.Class >= 0)
            .OrderBy(f => f.Class).ThenBy(f => f.File.Length).ThenBy(f => f.File, StringComparer.Ordinal).Select(f => f.File);
    }

    private static int ClassOf(string file, string query)
    {
        var name = file.AsSpan(file.LastIndexOf('/') + 1);
        if (name.StartsWith(query, StringComparison.OrdinalIgnoreCase)) return 0;
        if (file.StartsWith(query, StringComparison.OrdinalIgnoreCase)) return 1;
        if (name.Contains(query, StringComparison.OrdinalIgnoreCase)) return 2;
        if (file.Contains(query, StringComparison.OrdinalIgnoreCase)) return 3;
        var at = 0;
        foreach (var c in file)
            if (at < query.Length && char.ToUpperInvariant(c) == char.ToUpperInvariant(query[at])) at++;
        return at == query.Length ? 4 : -1;
    }
}
