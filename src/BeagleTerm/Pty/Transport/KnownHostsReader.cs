namespace BeagleTerm.Pty.Transport;

/// <summary>
/// The hosts this computer has connected to before, read from <c>known_hosts</c> to suggest in
/// the "Connect to a host" box. Someone with no <c>~/.ssh/config</c> still has these: every host
/// they ever reached with ssh left a line.
/// <para>
/// Read only, never written. Only plain host names are listed: a hashed entry
/// (<c>|1|salt|hash</c>, <c>HashKnownHosts yes</c>) cannot be read back to a name, and a
/// <c>@cert-authority</c> / <c>@revoked</c> line or a wildcard pattern names no one host.
/// </para>
/// </summary>
internal static class KnownHostsReader
{
    /// <summary>The most hosts listed; a file larger than this is someone's whole fleet history.</summary>
    internal const int MaxHosts = 200;

    /// <summary>Bytes read at most, so a huge file cannot stall the picker.</summary>
    internal const long MaxBytes = 2 * 1024 * 1024;

    /// <summary>
    /// The file the connect itself checks host keys against: the isolated test file when the
    /// test variable names one (security rule 4), else <c>~/.ssh/known_hosts</c>.
    /// </summary>
    internal static string DefaultPath()
    {
        var isolated = Environment.GetEnvironmentVariable(SshSettingsBuilder.TestKnownHostsEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(isolated)) return Path.GetFullPath(isolated);
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", "known_hosts");
    }

    /// <summary>(host, port) per distinct plain entry, newest line last in the file first in the list.</summary>
    internal static IReadOnlyList<(string Host, int? Port)> ListHosts(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return [];
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            var text = new char[(int)Math.Min(info.Length, MaxBytes)];
            var read = reader.ReadBlock(text, 0, text.Length);
            return Parse(new string(text, 0, read).Split('\n'));
        }
        catch (IOException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
    }

    internal static IReadOnlyList<(string Host, int? Port)> Parse(IEnumerable<string> lines)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hosts = new List<(string Host, int? Port)>();
        // Later lines are more recent additions; list those first.
        foreach (var raw in lines.Reverse())
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith('@') || line.StartsWith('|'))
                continue;
            var space = line.IndexOfAny([' ', '\t']);
            if (space <= 0) continue;
            // One line may name several aliases of one host ("name,10.0.0.7"); the first is the
            // name it was reached by.
            var first = line[..space].Split(',')[0];
            if (first.StartsWith('|') || first.StartsWith('!') || first.IndexOfAny(['*', '?']) >= 0)
                continue;

            string host;
            int? port = null;
            if (first.StartsWith('['))
            {
                var close = first.IndexOf(']');
                if (close < 0) continue;
                host = first[1..close];
                var after = first[(close + 1)..];
                if (after.StartsWith(':') && int.TryParse(after[1..], out var p) && p is >= 1 and <= 65535 && p != 22)
                    port = p;
            }
            else host = first;

            if (host.Length == 0 || host.Length > 253) continue;
            var key = port is null ? host : $"{host}:{port}";
            if (!seen.Add(key)) continue;
            hosts.Add((host, port));
            if (hosts.Count >= MaxHosts) break;
        }
        return hosts;
    }
}
