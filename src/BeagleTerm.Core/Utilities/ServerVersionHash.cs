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
internal static class ServerVersionHash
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

        var manifest = new StringBuilder();
        foreach (var (relative, full) in EnumerateManifestFiles(directory))
        {
            manifest.Append(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(full))));
            manifest.Append("  ");
            manifest.Append(relative);
            manifest.Append('\n');
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(manifest.ToString())));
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
    public static string Compute(string filePath)
        => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(filePath)));
}
