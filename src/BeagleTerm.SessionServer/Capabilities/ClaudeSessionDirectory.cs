using System.Text;
using System.Text.Json;
using BeagleTerm.Capabilities;

namespace BeagleTerm.SessionServer.Capabilities;

/// <summary>
/// Where Claude Code keeps its conversations on THIS host, and the directory one was started in. The one place that finds
/// a conversation's file: whoever reads one asks <see cref="Find"/>.
///
/// <para>
/// Claude Code keeps each conversation as <c>&lt;config&gt;/projects/&lt;encoded cwd&gt;/&lt;session id&gt;.jsonl</c>
/// (<c>&lt;config&gt;</c> is <c>CLAUDE_CONFIG_DIR</c>, else <c>~/.claude</c>), and its lines record the
/// <c>sessionId</c> and the <c>cwd</c>. A lost terminal whose record predates recorded start
/// directories but whose argv names its conversation (<c>claude --resume &lt;id&gt;</c>) can therefore be
/// restarted where it ran: the answer is the conversation's own record, not a guess. A
/// <c>--continue</c> names no conversation and is never mapped here.
/// </para>
/// <para>
/// The id is client-supplied, so it is held to a UUID before it becomes part of a path, and every
/// file read must resolve inside the projects directory (<see cref="Contained"/>): no reparse point (symlink, junction) is
/// followed, either as a project directory or as the conversation file, and the final path is
/// compared against the root. Reads are bounded (<see cref="MaxReadBytes"/>).
/// </para>
/// </summary>
internal static class ClaudeSessionDirectory
{
    /// <summary>How much of a conversation file is read looking for its directory. The cwd is on its first lines.</summary>
    internal const int MaxReadBytes = 4 * 1024 * 1024;

    /// <summary>This host's Claude Code projects directory.</summary>
    internal static string DefaultProjectsRoot()
    {
        var config = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        if (string.IsNullOrWhiteSpace(config))
            config = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
        return ProjectsRootIn(config);
    }

    /// <summary>The projects directory of one Claude Code config directory.</summary>
    internal static string ProjectsRootIn(string configDir) => Path.Combine(configDir, "projects");

    /// <summary>
    /// The file of <paramref name="sessionId"/> under <paramref name="projectsRoot"/>, or null. Searched by name rather than by
    /// re-deriving the project folder, whose naming is the CLI's to change. Never throws for what the filesystem holds.
    /// </summary>
    internal static FileInfo? Find(string projectsRoot, string? sessionId) => FindAll(projectsRoot, sessionId).FirstOrDefault();

    /// <summary>Every file named by <paramref name="sessionId"/>: a conversation's file may have been copied to another project.</summary>
    private static List<FileInfo> FindAll(string projectsRoot, string? sessionId)
    {
        var found = new List<FileInfo>();
        if (!ClaudeTurnTail.IsUuid(sessionId)) return found;
        // Claude Code names its files by the lowercase id; an argv may spell it in either case, and
        // a case-sensitive filesystem would miss the file.
        string[] names = sessionId == sessionId!.ToLowerInvariant() ? [sessionId] : [sessionId, sessionId.ToLowerInvariant()];
        try
        {
            var root = new DirectoryInfo(Path.GetFullPath(projectsRoot));
            if (!root.Exists) return found;
            foreach (var project in root.EnumerateDirectories())
            {
                try
                {
                    // A project directory that is a link could point anywhere: not followed.
                    if ((project.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    foreach (var name in names)
                    {
                        var file = new FileInfo(Path.Combine(project.FullName, name + ".jsonl"));
                        if (!Contained(root, project, file)) continue;
                        found.Add(file);
                        break;
                    }
                }
                catch (Exception ex) when (IsFilesystemError(ex)) { }
            }
        }
        catch (Exception ex) when (IsFilesystemError(ex)) { }
        return found;
    }

    /// <summary>The file exists, is no link, and is a direct child of a direct child of the root.</summary>
    internal static bool Contained(DirectoryInfo root, DirectoryInfo project, FileInfo file)
    {
        if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0) return false;
        var rootPath = Path.TrimEndingDirectorySeparator(root.FullName);
        var projectPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(project.FullName));
        var full = Path.GetFullPath(file.FullName);
        return string.Equals(Path.GetDirectoryName(full), projectPath, PathComparison)
               && string.Equals(Path.GetDirectoryName(projectPath), rootPath, PathComparison);
    }

    /// <summary>Claude Code's directory name for a cwd: every character that is not a letter or digit becomes '-'.</summary>
    internal static string Encode(string cwd)
    {
        var sb = new StringBuilder(cwd.Length);
        foreach (var c in cwd) sb.Append(c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' ? c : '-');
        return sb.ToString();
    }

    /// <summary>
    /// Where <paramref name="sessionId"/> was started, read under <paramref name="projectsRoot"/>.
    /// Never throws for what the filesystem holds; an unreadable file is skipped.
    /// </summary>
    internal static ClaudeSessionCwdResponse Locate(string projectsRoot, string? sessionId)
    {
        if (!ClaudeTurnTail.IsUuid(sessionId)) return new ClaudeSessionCwdResponse(null, "invalid-id");

        string? anyRecordedCwd = null;
        var files = FindAll(projectsRoot, sessionId);
        foreach (var file in files)
        {
            var cwd = RecordedCwd(file.FullName, sessionId!, file.Directory!.Name, out var other);
            anyRecordedCwd ??= other;
            if (cwd is not null)
                return Directory.Exists(cwd)
                    ? new ClaudeSessionCwdResponse(cwd, "found")
                    : new ClaudeSessionCwdResponse(null, "missing-dir");
        }

        // The conversation recorded a cwd, but none whose encoding names the project directory it
        // sits in (a long path Claude Code shortened): the session's own record still proves it.
        if (anyRecordedCwd is not null)
            return Directory.Exists(anyRecordedCwd)
                ? new ClaudeSessionCwdResponse(anyRecordedCwd, "found")
                : new ClaudeSessionCwdResponse(null, "missing-dir");
        return new ClaudeSessionCwdResponse(null, files.Count > 0 ? "no-cwd" : "not-found");
    }

    /// <summary>
    /// The first <c>cwd</c> recorded on a line of this session whose encoding is the project
    /// directory's name; <paramref name="firstRecorded"/> is the first recorded at all.
    /// </summary>
    private static string? RecordedCwd(string path, string sessionId, string projectDirName, out string? firstRecorded)
    {
        firstRecorded = null;
        byte[] bytes;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var length = (int)Math.Min(stream.Length, MaxReadBytes);
            bytes = new byte[length];
            var read = 0;
            while (read < length)
            {
                var n = stream.Read(bytes, read, length - read);
                if (n == 0) break;
                read += n;
            }
            if (read < length) Array.Resize(ref bytes, read);
        }
        catch (Exception ex) when (IsFilesystemError(ex))
        {
            return null;
        }

        var span = bytes.AsSpan();
        while (span.Length > 0)
        {
            var nl = span.IndexOf((byte)'\n');
            // A line cut off by the read bound is not parsed.
            if (nl < 0 && bytes.Length >= MaxReadBytes) break;
            var line = nl < 0 ? span : span[..nl];
            span = nl < 0 ? [] : span[(nl + 1)..];
            if (line.IsEmpty) continue;

            string? cwd;
            try
            {
                var reader = new Utf8JsonReader(line);
                using var doc = JsonDocument.ParseValue(ref reader);
                var obj = doc.RootElement;
                if (obj.ValueKind != JsonValueKind.Object) continue;
                if (!obj.TryGetProperty("sessionId", out var sid) || sid.ValueKind != JsonValueKind.String
                    || !string.Equals(sid.GetString(), sessionId, StringComparison.OrdinalIgnoreCase)) continue;
                if (!obj.TryGetProperty("cwd", out var c) || c.ValueKind != JsonValueKind.String) continue;
                cwd = c.GetString();
            }
            catch (JsonException)
            {
                continue;
            }
            if (string.IsNullOrEmpty(cwd) || !Path.IsPathFullyQualified(cwd)) continue;
            firstRecorded ??= cwd;
            if (string.Equals(Encode(cwd), projectDirName, StringComparison.Ordinal)) return cwd;
        }
        return null;
    }

    internal static StringComparison PathComparison =>
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    internal static bool IsFilesystemError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException
            or NotSupportedException;
}
