using System.Security.Cryptography;
using System.Text;

namespace BeagleTerm.Utilities;

/// <summary>
/// Version hash for a deployed session-server payload. The remote stores whatever string we
/// wrote at deploy time; a later connect compares that stored string against this one and
/// redeploys when they differ. So this value must change whenever ANY part of the payload
/// changes, and must not change otherwise.
///
/// <para>
/// <b>It used to hash one file.</b> <c>BeagleTerm.SessionServer.dll</c>, out of 109 files in
/// the framework-dependent payload and 296 in the self-contained one. Everything else was
/// invisible to staleness detection: <c>BeagleTerm.Core.dll</c>, <c>.Services.dll</c>,
/// <c>.Capabilities.dll</c>, the embedded PsBash module, every dependency, and for the
/// self-contained layout the entire .NET runtime. A release that changed only those shipped a
/// hash identical to the previous one, so every remote host kept running the old server —
/// silently, and forever, because nothing ever reported a version mismatch.
/// </para>
/// <para>
/// The shipped artifacts proved it: <c>linux-x64.hash</c> and <c>linux-x64-fd.hash</c> were
/// byte-identical, though those two payloads are 139&#160;MB and 60&#160;MB. The hash could not
/// tell a self-contained server from a framework-dependent one.
/// </para>
/// </summary>
public static class ServerVersionHash
{
    /// <summary>
    /// Files excluded from the manifest. Deploy deletes <c>*.pdb</c> on the remote
    /// (see the extract step in both transports), so hashing them here would make the
    /// local payload permanently differ from what is actually installed.
    /// </summary>
    private const string ExcludedExtension = ".pdb";

    /// <summary>
    /// Content hash of an entire payload directory.
    ///
    /// <para>
    /// <b>The manifest format is a contract</b>, because <c>scripts/build.sh</c> produces the
    /// same value in shell for the shipped <c>.hash</c> sidecar. It is exactly the output of
    /// <c>sha256sum</c> over every file, sorted by relative path, hashed again:
    /// </para>
    /// <code>
    /// {sha256-of-file}  {relative/path}\n     (two spaces, as sha256sum prints)
    /// </code>
    /// <para>
    /// Paths use <c>/</c> and sort by ordinal (shell side: <c>LC_ALL=C sort</c>), so Windows
    /// and Linux agree. <c>ServerVersionHashManifestTests</c> pins the construction, and
    /// <c>ServerVersionHashShellParityTests</c> runs the shell implementation against this one
    /// so the two cannot drift apart unnoticed.
    /// </para>
    /// </summary>
    /// <returns>Lowercase hex SHA-256, or null when the directory does not exist.</returns>
    public static string? ComputeDirectory(string directory)
    {
        if (!Directory.Exists(directory)) return null;

        var files = EnumerateManifestFiles(directory).ToArray();

        // Each file is streamed, never loaded whole (the self-contained payload is ~140 MB, and
        // ReadAllBytes put every file on the LOH in turn), and the files are hashed in parallel —
        // the manifest is assembled afterwards in manifest order, so parallelism cannot reorder it.
        var digests = new string[files.Length];
        Parallel.For(0, files.Length, i => digests[i] = HashFile(files[i].Full));

        var manifest = new StringBuilder();
        for (var i = 0; i < files.Length; i++)
        {
            manifest.Append(digests[i]);
            manifest.Append("  ");
            manifest.Append(files[i].Relative);
            manifest.Append('\n');
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(manifest.ToString())));
    }

    private static string HashFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 1 << 16, FileOptions.SequentialScan);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Fingerprint, string Hash)>
        Memo = new(StringComparer.Ordinal);

    /// <summary>
    /// <see cref="ComputeDirectory"/>, computed once per process per payload. The connect path
    /// and the doctor resolve the local hash on every bootstrap; with no shipped <c>.hash</c>
    /// sidecar (a dev build before the csproj wrote one) each of them re-read the whole payload.
    ///
    /// <para>
    /// The cache is keyed by the directory and validated by a fingerprint of the manifest's
    /// METADATA — every file's relative path, length and last-write time — which costs one
    /// directory walk and no file reads. Any added, removed, resized or rewritten file changes the
    /// fingerprint and forces a recompute, so a rebuilt payload is never answered with the old
    /// hash. Callers that must hash the bytes regardless (the <c>--hash-dir</c> CLI that writes
    /// the sidecar, the tests that pin the format) use <see cref="ComputeDirectory"/> directly.
    /// </para>
    /// </summary>
    public static string? ComputeDirectoryMemoized(string directory)
    {
        if (!Directory.Exists(directory)) return null;

        var key = Path.GetFullPath(directory);
        var fingerprint = Fingerprint(key);
        if (Memo.TryGetValue(key, out var cached) && cached.Fingerprint == fingerprint)
            return cached.Hash;

        var hash = ComputeDirectory(key);
        if (hash is null) return null;
        Memo[key] = (fingerprint, hash);
        return hash;
    }

    /// <summary>Metadata-only identity of a payload: path, length and mtime of every manifest file.</summary>
    internal static string Fingerprint(string directory)
    {
        // DirectoryInfo enumeration fills Length/LastWriteTime from the directory listing itself,
        // so this is one walk and no per-file stat.
        var files = new DirectoryInfo(directory).EnumerateFiles("*", SearchOption.AllDirectories)
            .Where(f => !f.Name.EndsWith(ExcludedExtension, StringComparison.OrdinalIgnoreCase))
            .Select(f => (Relative: Path.GetRelativePath(directory, f.FullName).Replace('\\', '/'), Info: f))
            .OrderBy(x => x.Relative, StringComparer.Ordinal);
        var sb = new StringBuilder();
        foreach (var (relative, info) in files)
        {
            sb.Append(relative).Append('\0')
              .Append(info.Length).Append('\0')
              .Append(info.LastWriteTimeUtc.Ticks).Append('\n');
        }
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    /// <summary>
    /// The payload's files as (relative path, full path), in manifest order. Exposed for the
    /// tests that pin the ordering rule — an ordering difference between here and the shell
    /// would produce two different hashes for one payload, and the only symptom would be a
    /// redeploy on every single connect.
    /// </summary>
    internal static IEnumerable<(string Relative, string Full)> EnumerateManifestFiles(string directory)
        => Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .Where(f => !f.EndsWith(ExcludedExtension, StringComparison.OrdinalIgnoreCase))
            .Select(f => (Relative: Path.GetRelativePath(directory, f).Replace('\\', '/'), Full: f))
            .OrderBy(x => x.Relative, StringComparer.Ordinal);

    /// <summary>
    /// Hash of a single file. Retained only for callers that genuinely mean one file; it is NOT
    /// the staleness hash — see the type summary for why that was wrong.
    /// </summary>
    public static string Compute(string filePath) => HashFile(filePath);
}
