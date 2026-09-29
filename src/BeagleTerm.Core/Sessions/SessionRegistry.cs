using System.Globalization;
using System.Text;
using BeagleTerm.Utilities;

namespace BeagleTerm.Sessions;

/// <summary>
/// Persists session metadata to ~/.config/beagleterm/sessions.kdl.
/// Provides atomic save, load, and PID-based session validation.
/// </summary>
[Obsolete("KDL persistence is replaced by SessionStore (SQLite). Retained for one-time migration only.")]
public sealed class SessionRegistry
{
    private readonly string _filePath;

    public SessionRegistry()
        : this(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".config", "beagleterm", "sessions.kdl"))
    {
    }

    public SessionRegistry(string filePath)
    {
        _filePath = filePath;
    }

    /// <summary>The file this registry saves to.</summary>
    internal string FilePath => _filePath;

    /// <summary>
    /// Atomically writes session metadata to the KDL file.
    /// Creates the config directory if it does not exist.
    /// </summary>
    public void Save(IEnumerable<SessionInfo> sessions)
    {
        var dir = Path.GetDirectoryName(_filePath)!;
        if (!Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        var sb = new StringBuilder();
        sb.AppendLine("sessions {");

        foreach (var s in sessions)
        {
            sb.AppendLine($"  session \"{Utilities.ProcessUtils.EscapeKdl(s.Name)}\" {{");
            sb.AppendLine($"    id \"{Utilities.ProcessUtils.EscapeKdl(s.Id)}\"");
            sb.AppendLine($"    command \"{Utilities.ProcessUtils.EscapeKdl(s.Command)}\"");
            sb.AppendLine($"    cwd \"{Utilities.ProcessUtils.EscapeKdl(s.Cwd)}\"");
            sb.AppendLine($"    host \"{Utilities.ProcessUtils.EscapeKdl(s.Host)}\"");
            sb.AppendLine($"    transport-kind \"{Utilities.ProcessUtils.EscapeKdl(s.TransportKind)}\"");
            sb.AppendLine($"    pid \"{s.Pid}\"");
            sb.AppendLine($"    state \"{s.State.ToString().ToLowerInvariant()}\"");
            sb.AppendLine($"    created \"{s.Created.ToString("o", CultureInfo.InvariantCulture)}\"");
            sb.AppendLine($"    last-attached \"{s.LastAttached.ToString("o", CultureInfo.InvariantCulture)}\"");
            sb.AppendLine("  }");
        }

        sb.AppendLine("}");

        // Atomic write: write to temp file, then rename. Use a unique temp
        // suffix per call so parallel callers (test parallelism, two GUI
        // sessions sharing $HOME on the same Windows account) cannot collide
        // on the same `.tmp` filename. Retry briefly if the OS still holds a
        // handle from a sibling write.
        var content = sb.ToString();
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var tempPath = _filePath + "." + Environment.ProcessId + "."
                + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            try
            {
                File.WriteAllText(tempPath, content, Encoding.UTF8);
                File.Move(tempPath, _filePath, overwrite: true);
                return;
            }
            // UnauthorizedAccessException too: Windows reports a replace that loses to another
            // handle on the target (a sibling writer mid-replace, a reader without delete share)
            // as ERROR_ACCESS_DENIED, not as a sharing violation — the very race this retries.
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                try { File.Delete(tempPath); } catch { }
                if (attempt == 4) throw;
                System.Threading.Thread.Sleep(50 * (attempt + 1));
            }
        }
    }

    /// <summary>
    /// Loads session metadata from the KDL file.
    /// Returns an empty list if the file does not exist.
    /// </summary>
    public List<SessionInfo> Load()
    {
        if (!File.Exists(_filePath))
            return [];

        var content = File.ReadAllText(_filePath);
        return Parse(content);
    }

    /// <summary>
    /// Checks whether session PIDs are still alive and updates state accordingly.
    /// Sessions with State=Running whose PID is dead become Exited.
    /// Sessions with State=Detached whose PID is dead become Exited.
    /// </summary>
    public void ValidateSessions(List<SessionInfo> sessions)
    {
        foreach (var session in sessions)
        {
            if (session.State is SessionState.Exited)
                continue;

            if (session.Pid <= 0 || !Utilities.ProcessUtils.IsProcessAlive(session.Pid))
            {
                session.State = SessionState.Exited;
            }
        }
    }

    internal static List<SessionInfo> Parse(string content)
    {
        var sessions = new List<SessionInfo>();
        var reader = new KdlReader(content);

        if (!reader.TryEnterBlock("sessions"))
            return sessions;

        while (reader.TryReadNode(out var nodeName, out var nodeValue))
        {
            if (nodeName != "session")
            {
                reader.SkipBlock();
                continue;
            }

            var name = nodeValue ?? "";

            if (!reader.TryEnterCurrentBlock())
                continue;

            string id = "";
            string command = "";
            string cwd = "";
            string host = "local";
            string transportKind = "local";
            int pid = -1;
            var state = SessionState.Detached;
            var created = DateTime.UtcNow;
            var lastAttached = DateTime.UtcNow;

            while (reader.TryReadNode(out var propName, out var propValue))
            {
                switch (propName)
                {
                    case "id":
                        id = propValue ?? "";
                        break;
                    case "command":
                        command = propValue ?? "";
                        break;
                    case "cwd":
                        cwd = propValue ?? "";
                        break;
                    case "host":
                        host = propValue ?? "local";
                        break;
                    case "transport-kind":
                        transportKind = propValue ?? "local";
                        break;
                    case "pid":
                        if (propValue is not null && int.TryParse(propValue, out var parsedPid))
                            pid = parsedPid;
                        break;
                    case "state":
                        state = ParseState(propValue);
                        break;
                    case "created":
                        if (propValue is not null &&
                            DateTime.TryParse(propValue, CultureInfo.InvariantCulture,
                                DateTimeStyles.RoundtripKind, out var parsedCreated))
                            created = parsedCreated;
                        break;
                    case "last-attached":
                        if (propValue is not null &&
                            DateTime.TryParse(propValue, CultureInfo.InvariantCulture,
                                DateTimeStyles.RoundtripKind, out var parsedLastAttached))
                            lastAttached = parsedLastAttached;
                        break;
                    default:
                        reader.SkipBlock();
                        break;
                }
            }

            if (string.IsNullOrEmpty(id))
                continue;

            sessions.Add(new SessionInfo
            {
                Id = id,
                Name = name,
                Command = command,
                Cwd = cwd,
                Host = host,
                TransportKind = transportKind,
                Pid = pid,
                State = state,
                Created = created,
                LastAttached = lastAttached
            });
        }

        return sessions;
    }

    private static SessionState ParseState(string? value)
    {
        return value?.ToLowerInvariant() switch
        {
            "running" => SessionState.Running,
            "detached" => SessionState.Detached,
            "exited" => SessionState.Exited,
            "unreachable" => SessionState.Unreachable,
            _ => SessionState.Detached
        };
    }

}
