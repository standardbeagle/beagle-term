using System.Text;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary>
/// The pictures attached to a task, for the planner to look at: copies in a folder of their own, for as long as the plan is written. The
/// planner may read that folder beside the code, so nothing else is ever in it, and the copy of the code gets nothing it does not have.
/// </summary>
internal sealed class PlanPictures : IDisposable
{
    internal const int MaxPictures = 8;
    internal const long MaxBytes = 10 * 1024 * 1024;

    // What both planners can look at. Any other kind is left out by name.
    private static readonly HashSet<string> Kinds = new(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg", ".gif", ".webp" };

    private PlanPictures(string folder, IReadOnlyList<string> paths) => (Folder, Paths) = (folder, paths);

    public string Folder { get; }
    public IReadOnlyList<string> Paths { get; }

    internal static bool IsPicture(string name) => Kinds.Contains(Path.GetExtension(name));

    /// <summary>Why a picture is not given; null when it is.</summary>
    internal static string? Refusal(BacklogFile file, int given) =>
        given >= MaxPictures ? $"at most {MaxPictures} pictures are given"
        : file.Bytes > MaxBytes ? $"a picture is given up to {MaxBytes / (1024 * 1024)} MB" : null;

    /// <summary>Copies them; null when there are none.</summary>
    /// <exception cref="IOException">One could not be read.</exception>
    internal static async Task<PlanPictures?> CopyAsync(IReadOnlyList<BacklogFile>? pictures, CancellationToken ct)
    {
        if (pictures is not { Count: > 0 }) return null;
        var copies = new PlanPictures(Directory.CreateTempSubdirectory("beagle-plan-pictures-").FullName, // for this user only
            pictures.Select(p => p.Name).ToList());
        try
        {
            var paths = new List<string>();
            foreach (var p in pictures)
            {
                var to = Path.Combine(copies.Folder, p.Name);
                await using var from = new FileStream(RegularFileOpen.Open(p.Path, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.None), FileAccess.Read, 1);
                if (from.Length > MaxBytes) throw new IOException("a picture has grown");
                await using var into = new FileStream(to, FileMode.CreateNew, FileAccess.Write);
                // As long as it was when it was opened: one that still grows is not followed.
                var buffer = new byte[81920];
                for (var left = from.Length; left > 0;)
                {
                    var read = await from.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, left)), ct).ConfigureAwait(false);
                    if (read == 0) break;
                    await into.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    left -= read;
                }
                paths.Add(to);
            }
            return new PlanPictures(copies.Folder, paths);
        }
        catch
        {
            copies.Dispose();
            throw;
        }
    }

    /// <summary>Adds them to the planner's question.</summary>
    internal void Tell(StringBuilder question) =>
        question.Append("\nThese pictures are attached to the task. Read each one with your file reading tool before you plan: ").AppendJoin(", ", Paths).Append('\n');

    public void Dispose()
    {
        try { Directory.Delete(Folder, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ServerLog.Log($"backlog plan: the copies of the pictures were not removed ({ex.GetType().Name})");
        }
    }
}
