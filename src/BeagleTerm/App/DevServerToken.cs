using System.Security.Cryptography;
using System.Text;
using BeagleTerm.Utilities;

namespace BeagleTerm.App;

/// <summary>
/// The dev server's per-launch secret. The dev backend listens on a loopback port, and a browser page is held off
/// by the Origin check, but a non-browser client sends no Origin, and any local process of any user can reach a
/// loopback port. So every WebSocket upgrade and every HTTP route but the health answers must carry
/// <see cref="HeaderName"/> with this token.
/// <para>
/// It is written to <see cref="FileVariable"/>'s file (the dev scripts set <c>&lt;repo&gt;/.beagle-dev/devserver-&lt;port&gt;.token</c>)
/// in an owner-only directory, mode 0600, and read from there by the only clients that need it: Vite's proxy, which
/// adds the header to what it forwards (the page never sees the token), and the E2E suite's direct clients.
/// Without the variable it goes in this instance's state directory, and the log says where.
/// </para>
/// </summary>
internal sealed class DevServerToken : IDisposable
{
    public const string FileVariable = "BEAGLE_DEV_TOKEN_FILE";
    public const string HeaderName = "X-Beagle-Dev-Token";

    public string Value { get; }
    /// <summary>The file it was written to; null until <see cref="Publish"/>.</summary>
    public string? FilePath { get; private set; }

    private DevServerToken(string value, Func<int, string> fileFor, bool chosen)
    {
        Value = value;
        _fileFor = fileFor;
        _chosen = chosen;
    }

    /// <summary>
    /// The file the token goes in: the variable's; else, for a backend run from a source tree, the one Vite's proxy
    /// reads by default (<c>&lt;repo&gt;/.beagle-dev/devserver-&lt;port&gt;.token</c>), so a bare <c>dotnet run --dev-server</c>
    /// works with <c>pnpm dev</c> as it is; else dev/devserver-&lt;port&gt;.token in the state directory.
    /// </summary>
    internal static string FileFor(int port, Func<string, string?> getenv, PathSettings settings, string? startDirectory = null)
    {
        if (getenv(FileVariable) is { Length: > 0 } configured) return Path.GetFullPath(configured);
        var name = $"devserver-{port}.token";
        return SourceTreeRoot(startDirectory ?? AppContext.BaseDirectory) is { } repo
            ? Path.Combine(repo, ".beagle-dev", name)
            : Path.Combine(BeagleTermPaths.StateDirectory(settings), "dev", name); // a directory of its own: it is made 0700
    }

    /// <summary>The nearest directory at or above <paramref name="start"/> holding BeagleTerm.sln; null when none does.</summary>
    internal static string? SourceTreeRoot(string start)
    {
        for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "BeagleTerm.sln"))) return dir.FullName;
        }
        return null;
    }

    /// <summary>A fresh token, not written yet (<see cref="Publish"/>).</summary>
    /// <param name="fileFor">The file it goes in, by the port: a backend that chooses its port knows it only once it listens.</param>
    /// <param name="chosen">The user named the file (<see cref="FileVariable"/>): its directory is theirs, checked and never changed.</param>
    internal static DevServerToken New(Func<int, string> fileFor, bool chosen = false)
    {
        var value = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return new DevServerToken(value, fileFor, chosen);
    }

    private readonly Func<int, string> _fileFor;
    private readonly bool _chosen;

    /// <summary>
    /// Writes the token, owner-only, for the clients of <paramref name="port"/> to read. Only by a backend that is listening: the file names the token
    /// of whoever serves the port. Its directory is made 0700; one the user chose and made is used when nobody else can
    /// write in it.
    /// </summary>
    internal void Publish(int port)
    {
        FilePath = _fileFor(port);
        var directory = Path.GetDirectoryName(FilePath)!;
        if (_chosen) PrivateDirectory.EnsureUserChosen(directory);
        else PrivateDirectory.Ensure(directory);
        // Whole or not at all: a reader never sees half of it, nor a gap where the last one was.
        var fresh = FilePath + ".new";
        OwnerOnlyFile.WriteAllText(fresh, Value);
        File.Move(fresh, FilePath, overwrite: true);
    }

    /// <summary>Whether <paramref name="presented"/> is the token, compared in constant time.</summary>
    public bool Matches(string? presented) =>
        presented is not null
        && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(presented), Encoding.UTF8.GetBytes(Value));

    /// <summary>The answers that carry no data and that supervisors poll without a token: <c>/</c> and <c>/health*</c>.</summary>
    internal static bool IsOpenPath(string path) =>
        path is "/" or "/health" || path.StartsWith("/health/", StringComparison.Ordinal);

    /// <summary>
    /// Removes the file if it still holds this launch's token (a newer backend's is left alone). Before the port is let go:
    /// the next backend writes its own only once it has the port, so the two cannot cross.
    /// </summary>
    public void Dispose()
    {
        try
        {
            if (FilePath is not null && new FileInfo(FilePath) is { Exists: true } file && file.Length == Value.Length && File.ReadAllText(FilePath) == Value) file.Delete();
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
