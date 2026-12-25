using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace BeagleTerm.Pty.Transport;

/// <summary>
/// An update of a host's session server that sends only the files the host does not have. Most of a payload (the .NET
/// runtime, the libraries) is the same from version to version, and the whole archive took half a minute on a home line.
///
/// <para>
/// The host says which contents its install holds (<see cref="InventoryScript"/>, hashed there and then, never a
/// recorded list). <see cref="BuildAsync"/> writes an archive of the missing contents, each once, with the payload's
/// manifest and a plan. The stage step (<see cref="AssembleScript"/>) puts the set together in the staging directory,
/// from what was sent and from COPIES of the installed files, and hashes every file of it: the manifest of what is really
/// there must hash to the payload's version hash (<see cref="BeagleTerm.Utilities.ServerVersionHash"/> is that very
/// construction). The install is only read, and nothing of this is run or swapped in before the proof.
/// </para>
/// <para>
/// Anything that is off (no hash tool, a payload that is not plain files, a file changed meanwhile, a wrong proof) means the
/// whole archive is sent, as for a new host. Model: <c>changed-files-upload</c>.
/// </para>
/// </summary>
internal static partial class ChangedFilesUpload
{
    /// <summary>A file the host has: <c>&lt;sha256&gt;  &lt;path in the install directory&gt;</c>.</summary>
    internal const string HaveMarker = "BEAGLE_HAVE=";

    /// <summary>The stage name of a set that could not be put together or proven: the caller sends the whole archive.</summary>
    internal const string FailedStage = "changed";

    /// <summary>Where the archive unpacks inside the staging directory; gone before the payload is looked at.</summary>
    private const string SentDir = ".sent";

    /// <summary>An archive this close to the whole one is not worth its extra steps.</summary>
    private const double WorthwhileShare = 0.8;

    /// <summary>What was built: its size, the size of what it unpacks to, and how many files the host keeps.</summary>
    internal sealed record Built(long Bytes, long UnpackedBytes, int Sent, int Kept);

    /// <summary>
    /// Whether the whole archive must follow a changed-files stage that ended with <paramref name="report"/>: whenever nothing
    /// was staged, except for a server that does not run on this host, which was proven to be the very same files.
    /// </summary>
    internal static bool NeedsWholeArchive(StagedDeploy.Report report) => !report.Staged && report.FailedStage != "verify";

    /// <summary>
    /// Paths that are safe as bare shell words, in a <c>read</c> line and in <c>xargs</c>, and stay inside the directory.
    /// A payload with any other path is sent whole.
    /// </summary>
    internal static bool IsPlainPath(string path) =>
        PlainPath().IsMatch(path) && !path.Split('/').Any(s => s is "" or "." or "..");

    [GeneratedRegex(@"\A[A-Za-z0-9_.+][A-Za-z0-9_.+/-]*\z")]
    private static partial Regex PlainPath();

    /// <summary>Sets <c>$_H</c> to the host's SHA-256 command (both print <c>hash, two spaces, path</c>), or to nothing.</summary>
    private const string HashToolScript =
        "_H=; if command -v sha256sum >/dev/null 2>&1; then _H=sha256sum; " +
        "elif command -v shasum >/dev/null 2>&1; then _H='shasum -a 256'; fi";

    /// <summary>Some builds of the tool (Git's on Windows) mark a file as binary with a star where the manifest has a space.</summary>
    private const string TwoSpacesScript = @"sed 's/^\(.\{64\}\) \*/\1  /'";

    /// <summary>
    /// Prints a <see cref="HaveMarker"/> line for each of the payload's paths that the install has. Only those are read:
    /// the install directory also holds logs and data. Null when the payload has a path that is not plain.
    /// </summary>
    internal static string? InventoryScript(RemoteHostLayout layout, IEnumerable<string> payloadPaths)
    {
        // The self-contained server is installed under another name than it has in the archive.
        var paths = payloadPaths.Append(StagedDeploy.ServerBinaryName).ToList();
        if (!paths.All(IsPlainPath)) return null;
        return $"_D=\"$HOME/{layout.ServerDirName}\"; {HashToolScript}; " +
               "if [ -n \"$_H\" ] && [ -d \"$_D\" ]; then ( cd \"$_D\" && " +
               $"printf '%s\\n' {string.Join(' ', paths)} | xargs $_H 2>/dev/null | {TwoSpacesScript} | sed 's/^/{HaveMarker}/' ); fi; :";
    }

    /// <summary>The host's contents, hash to path. Lines that are not a hash and a plain path are left out.</summary>
    internal static Dictionary<string, string> ParseInventory(string? output)
    {
        var have = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var raw in (output ?? string.Empty).Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (!line.StartsWith(HaveMarker, StringComparison.Ordinal)) continue;
            line = line[HaveMarker.Length..];
            if (line.Length <= 66 || line[64] != ' ' || line[65] != ' ') continue;
            var hash = line[..64];
            if (hash.All(char.IsAsciiHexDigitLower) && IsPlainPath(line[66..])) have.TryAdd(hash, line[66..]);
        }
        return have;
    }

    /// <summary>
    /// Writes the archive of what <paramref name="have"/> lacks to <paramref name="target"/>, read from the payload's own
    /// archive so that the sent files keep the modes it gives them. Null when the whole archive must be sent instead: the
    /// host has nothing, the archive is not the payload <paramref name="localHash"/> names, or little would be saved.
    /// </summary>
    internal static async Task<Built?> BuildAsync(string payloadTar, string localHash, IReadOnlyDictionary<string, string> have,
        string target, CancellationToken ct)
    {
        if (have.Count == 0) return null;

        var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var plan = new StringBuilder();
        var sent = new HashSet<string>(StringComparer.Ordinal);
        long sentBytes = 0;

        await using (var source = new FileStream(payloadTar, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true))
        await using (var unzipped = new GZipStream(source, CompressionMode.Decompress))
        await using (var reader = new TarReader(unzipped))
        await using (var file = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
        await using (var zipped = new GZipStream(file, CompressionLevel.Optimal))
        await using (var writer = new TarWriter(zipped, TarEntryFormat.Ustar))
        {
            while (await reader.GetNextEntryAsync(copyData: false, ct).ConfigureAwait(false) is { } entry)
            {
                if (entry.EntryType is TarEntryType.Directory or TarEntryType.GlobalExtendedAttributes) continue;
                if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile)) return null;

                var path = entry.Name.StartsWith("./", StringComparison.Ordinal) ? entry.Name[2..] : entry.Name;
                if (path.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase)) continue; // not part of the version hash, not installed
                if (!IsPlainPath(path)) return null;

                using var content = new MemoryStream(checked((int)entry.Length));
                if (entry.DataStream is { } data) await data.CopyToAsync(content, ct).ConfigureAwait(false);
                var hash = Convert.ToHexStringLower(SHA256.HashData(content.GetBuffer().AsSpan(0, (int)content.Length)));
                if (!files.TryAdd(path, hash)) return null;

                var kept = have.TryGetValue(hash, out var installed);
                if (!kept && sent.Add(hash))
                {
                    sentBytes += content.Length;
                    content.Position = 0;
                    await WriteAsync(hash, content).ConfigureAwait(false);
                }
                var executable = (entry.Mode & UnixFileMode.UserExecute) != 0;
                plan.Append(executable ? 'x' : '-').Append(' ')
                    .Append(kept ? "have/" + installed : "sent/" + hash).Append(' ')
                    .Append(path).Append('\n');
            }

            var manifest = string.Concat(files.Select(f => $"{f.Value}  {f.Key}\n"));
            if (Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(manifest))) != localHash) return null;
            await WriteAsync("manifest", new MemoryStream(Encoding.UTF8.GetBytes(manifest))).ConfigureAwait(false);
            await WriteAsync("plan", new MemoryStream(Encoding.UTF8.GetBytes(plan.ToString()))).ConfigureAwait(false);

            Task WriteAsync(string name, Stream data) => writer.WriteEntryAsync(
                new UstarTarEntry(TarEntryType.RegularFile, $"{SentDir}/{name}")
                {
                    DataStream = data,
                    Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead,
                }, ct);
        }

        var bytes = new FileInfo(target).Length;
        return bytes < new FileInfo(payloadTar).Length * WorthwhileShare
            ? new Built(bytes, sentBytes, sent.Count, files.Values.Count(h => !sent.Contains(h)))
            : null;
    }

    /// <summary>
    /// After the archive was unpacked into <c>$_ST</c>: puts the payload together there and proves it. Sets <c>$_F</c>
    /// (stage <see cref="FailedStage"/>) at the first thing that is off; the install <c>$_D</c> is only read.
    /// </summary>
    internal static string AssembleScript(string localHash) =>
        $"{HashToolScript}; _E=; _S=\"$_ST/{SentDir}\"; " +
        "if [ -z \"$_H\" ] || [ ! -s \"$_S/manifest\" ] || [ ! -s \"$_S/plan\" ]; then _E='nothing to check the files with'; else " +
        "while read -r _M _FROM _TO; do " +
        "case \"$_FROM\" in have/*) _FROM=\"$_D/${_FROM#have/}\";; sent/*) _FROM=\"$_S/${_FROM#sent/}\";; *) _FROM=;; esac; " +
        "case \"$_TO\" in */*) mkdir -p \"$_ST/${_TO%/*}\" 2>/dev/null;; esac; " +
        "if ! cp \"$_FROM\" \"$_ST/$_TO\" 2>/dev/null; then _E=\"could not copy $_TO\"; break; fi; " +
        "if [ \"$_M\" = x ] && ! chmod +x \"$_ST/$_TO\" 2>/dev/null; then _E=\"could not mark $_TO\"; break; fi; " +
        "done < \"$_S/plan\"; fi; " +
        "if [ -z \"$_E\" ]; then " +
        $"_P=$(cd \"$_ST\" && cut -c67- \"$_S/manifest\" | xargs $_H 2>/dev/null | {TwoSpacesScript} | $_H | cut -c1-64); " +
        $"[ \"$_P\" = {PosixShell.Quote(localHash)} ] || _E='the files do not add up to the version'; fi; " +
        "if [ -z \"$_E\" ]; then rm -rf \"$_S\" || _E='could not remove the sent files'; fi; " +
        $"[ -z \"$_E\" ] || _F=\"{FailedStage} $_E\"";
}
