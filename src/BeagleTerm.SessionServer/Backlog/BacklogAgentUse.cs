using System.Text.Json;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary>
/// How many cores an agent on this host usually uses, its builds and tests with it: learned from the agents that ran long enough, each
/// once. Kept in <c>backlog-agent-use.json</c> beside <c>backlog.db</c>. A file that can't be read counts as none, and losing it costs
/// nothing but the learning.
/// </summary>
internal sealed class BacklogAgentUse
{
    /// <summary>Until one was measured.</summary>
    internal const double StartValue = 1;
    /// <summary>Never less: agents that mostly waited would else let any number start at once.</summary>
    internal const double Least = 0.25;
    /// <summary>How much one agent changes it.</summary>
    internal const double Share = 0.2;
    private const long MaxBytes = 4096;

    private sealed record Doc(double Cores);

    private readonly string? _path;
    private double _cores = StartValue;

    /// <param name="path">The file; null keeps it in memory.</param>
    public BacklogAgentUse(string? path)
    {
        _path = path;
        if (path is null || !File.Exists(path)) return;
        try
        {
            if (new FileInfo(path).Length <= MaxBytes && JsonSerializer.Deserialize<Doc>(SharedFile.ReadAllText(path)) is { } doc && double.IsFinite(doc.Cores))
                _cores = Within(doc.Cores);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            ServerLog.Log($"backlog: what agents usually use could not be read ({ex.GetType().Name}); it is learned anew");
        }
    }

    public double Cores => Volatile.Read(ref _cores);

    /// <summary>One agent used this many cores on average since it started.</summary>
    public async Task LearnAsync(double used)
    {
        var cores = Within(Cores + Share * (used - Cores));
        Volatile.Write(ref _cores, cores);
        if (_path is null) return;
        try { await AtomicFile.WriteAllBytesAsync(_path, JsonSerializer.SerializeToUtf8Bytes(new Doc(cores))).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ServerLog.Log($"backlog: what agents usually use could not be saved ({ex.GetType().Name}); it holds in memory");
        }
    }

    private static double Within(double cores) => Math.Clamp(cores, Least, Environment.ProcessorCount);
}
