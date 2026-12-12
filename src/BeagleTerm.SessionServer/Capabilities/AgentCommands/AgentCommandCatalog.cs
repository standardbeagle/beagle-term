using System.Text;
using System.Text.Json;
using BeagleTerm.Capabilities;

namespace BeagleTerm.SessionServer.Capabilities.AgentCommands;

/// <summary>
/// The slash commands an agent CLI offers, as <c>agentcmd.list</c> answers them: a fixed table of each agent's common
/// built-ins, and the commands and skills its files define on THIS host, read and parsed here.
///
/// <para>
/// What is read out of a file is its name and the frontmatter <c>description</c> — never the body, the prompt it
/// holds, or any other field. Every walk is bounded (files, depth, bytes per file) and skips links, so a home
/// directory full of plugins, or a link loop, costs a bounded read; reaching a bound says <c>truncated</c>.
/// </para>
/// </summary>
/// <summary>Where each agent keeps its files on this host: the user's home, Claude Code's config dir, Codex's.</summary>
internal sealed record AgentHomes(string Home, string ClaudeHome, string CodexHome)
{
    /// <summary>The daemon's own: <c>CLAUDE_CONFIG_DIR</c> / <c>CODEX_HOME</c> when set, else under home.</summary>
    public static AgentHomes FromEnvironment()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return ForHome(home,
            Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR"),
            Environment.GetEnvironmentVariable("CODEX_HOME"));
    }

    public static AgentHomes ForHome(string home, string? claudeHome = null, string? codexHome = null) => new(home,
        string.IsNullOrEmpty(claudeHome) ? Path.Combine(home, ".claude") : claudeHome,
        string.IsNullOrEmpty(codexHome) ? Path.Combine(home, ".codex") : codexHome);
}

internal static class AgentCommandCatalog
{
    /// <summary>The most command and skill files read for one listing.</summary>
    internal const int MaxFiles = 1500;
    /// <summary>The most directory levels below a commands directory (<c>a/b/c.md</c> is <c>/a:b:c</c>).</summary>
    internal const int MaxDepth = 4;
    /// <summary>The most bytes read from the head of a file to find its frontmatter.</summary>
    internal const int MaxHeadBytes = 8 * 1024;
    /// <summary>A description is cut to one line of this many characters.</summary>
    internal const int MaxDescriptionChars = 160;
    /// <summary>How far up from the terminal's directory a project's <c>.claude</c> is looked for.</summary>
    internal const int MaxAncestors = 24;

    /// <summary>
    /// Each agent's common built-ins, most used first: what a phone offers before the host's own commands. Read off
    /// each CLI as it ships (Claude Code 2.1's command reference; the Codex and Antigravity binaries' command names),
    /// not remembered — a stale name typed into an agent is an error message.
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, IReadOnlyList<(string Name, string Description)>> Common =
        new Dictionary<string, IReadOnlyList<(string, string)>>(StringComparer.OrdinalIgnoreCase)
        {
            ["claude"] =
            [
                ("clear", "Start a new conversation with empty context"),
                ("compact", "Summarize the conversation so far to free up context"),
                ("resume", "Resume a conversation, or open the session picker"),
                ("model", "Switch the model"),
                ("effort", "Set the effort level"),
                ("usage", "Session cost, plan usage limits and activity"),
                ("context", "Show context usage"),
                ("plan", "Enter plan mode"),
                ("agents", "Create or manage subagents"),
                ("mcp", "Manage MCP server connections"),
                ("permissions", "Manage tool permission rules"),
                ("code-review", "Review the current diff for bugs"),
                ("diff", "Review the changes in the working tree"),
                ("rewind", "Rewind the conversation or code"),
                ("tasks", "View and manage background work"),
                ("skills", "List available skills"),
                ("init", "Initialize the project with a CLAUDE.md guide"),
                ("status", "Version, model, account and connectivity"),
                ("help", "Show help and available commands"),
            ],
            ["codex"] =
            [
                ("new", "Start a new conversation"),
                ("resume", "Resume a conversation"),
                ("model", "Choose the model and reasoning effort"),
                ("permissions", "Choose what Codex may do without asking"),
                ("review", "Review the current changes"),
                ("diff", "Show the git diff"),
                ("status", "Session configuration and token usage"),
                ("usage", "Usage limits"),
                ("mcp", "List the MCP tools"),
                ("goal", "Set a goal for the session"),
            ],
            ["agy"] =
            [
                ("resume", "Resume a conversation"),
                ("compact", "Summarize the conversation to free up context"),
                ("model", "Switch the model"),
                ("effort", "Set the effort level"),
                ("context", "Show context usage"),
                ("usage", "Show usage"),
                ("plan", "Plan before acting"),
                ("rewind", "Rewind the conversation"),
                ("agents", "Manage agents"),
                ("skills", "List skills"),
                ("mcp", "Manage MCP servers"),
                ("permissions", "Manage permissions"),
                ("help", "Show help"),
            ],
            ["gemini"] =
            [
                ("clear", "Clear the screen and conversation"),
                ("compress", "Replace the context with a summary"),
                ("chat", "Save, resume or list conversations"),
                ("memory", "Manage the instructional memory"),
                ("mcp", "List MCP servers and tools"),
                ("tools", "List the available tools"),
                ("stats", "Session statistics"),
                ("settings", "Open the settings"),
                ("help", "Show help"),
            ],
        };

    /// <summary>The listing for <paramref name="agent"/> running in <paramref name="cwd"/>.</summary>
    public static AgentCommandListResponse List(string? agent, string? cwd, AgentHomes homes)
    {
        if (string.IsNullOrEmpty(agent)) return new(null, [], []);
        var common = Common.TryGetValue(agent, out var table)
            ? table.Select(c => new AgentCommand(c.Name, c.Description, AgentCommandSources.BuiltIn)).ToList()
            : [];
        var reader = new Reader();
        switch (agent.ToLowerInvariant())
        {
            case "claude":
                ReadClaude(reader, cwd, homes);
                break;
            case "codex":
                // Codex's saved prompts: ~/.codex/prompts/<name>.md is /prompts:<name>.
                reader.Commands(Path.Combine(homes.CodexHome, "prompts"), "prompts:", AgentCommandSources.User, recurse: false);
                break;
        }
        var commonNames = common.Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var available = reader.Found.Values
            .Where(c => !commonNames.Contains(c.Name))
            .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return new(agent, common, available, reader.Truncated);
    }

    private static void ReadClaude(Reader reader, string? cwd, AgentHomes homes)
    {
        var claudeHome = homes.ClaudeHome;
        var home = homes.Home;

        // Lowest precedence first: a later source of the same name replaces an earlier one (project over user, as the
        // agent resolves it), plugins being namespaced never collide with either.
        ReadPlugins(reader, claudeHome);
        reader.Commands(Path.Combine(claudeHome, "commands"), "", AgentCommandSources.User, recurse: true);
        reader.Skills(Path.Combine(claudeHome, "skills"), "", AgentCommandSources.User);

        // The project's: the terminal's directory and each one above it, up to (not including) home. Nearest last,
        // so it wins.
        var projects = new List<string>();
        for (var dir = string.IsNullOrEmpty(cwd) ? null : new DirectoryInfo(cwd); dir is not null && projects.Count < MaxAncestors; dir = dir.Parent)
        {
            if (SamePath(dir.FullName, home)) break;
            projects.Add(dir.FullName);
        }
        projects.Reverse();
        foreach (var dir in projects)
        {
            var dotClaude = Path.Combine(dir, ".claude");
            if (SamePath(dotClaude, claudeHome)) continue;
            reader.Commands(Path.Combine(dotClaude, "commands"), "", AgentCommandSources.Project, recurse: true);
            reader.Skills(Path.Combine(dotClaude, "skills"), "", AgentCommandSources.Project);
        }
    }

    /// <summary>Installed plugins (<c>plugins/installed_plugins.json</c>) that settings do not switch off: their commands and skills as <c>plugin:name</c>.</summary>
    private static void ReadPlugins(Reader reader, string claudeHome)
    {
        var disabled = DisabledPlugins(Path.Combine(claudeHome, "settings.json"));
        foreach (var (id, path) in InstalledPlugins(Path.Combine(claudeHome, "plugins", "installed_plugins.json")))
        {
            if (disabled.Contains(id)) continue;
            var plugin = id.Split('@')[0];
            if (!IsSafeName(plugin)) continue;
            reader.Commands(Path.Combine(path, "commands"), plugin + ":", AgentCommandSources.Plugin, recurse: true);
            reader.Skills(Path.Combine(path, "skills"), plugin + ":", AgentCommandSources.Plugin);
        }
    }

    /// <summary><c>name@marketplace</c> → install path, for each installed plugin (the first install of each).</summary>
    internal static IEnumerable<(string Id, string Path)> InstalledPlugins(string file)
    {
        var text = ReadSmallFile(file, 4 * 1024 * 1024);
        if (text is null) yield break;
        JsonDocument doc;
        try { doc = JsonDocument.Parse(text); }
        catch (JsonException) { yield break; }
        using (doc)
        {
            if (!doc.RootElement.TryGetProperty("plugins", out var plugins) || plugins.ValueKind != JsonValueKind.Object) yield break;
            foreach (var p in plugins.EnumerateObject())
            {
                var installs = p.Value.ValueKind == JsonValueKind.Array ? p.Value.EnumerateArray().ToList() : [p.Value];
                foreach (var install in installs)
                {
                    if (install.ValueKind == JsonValueKind.Object && install.TryGetProperty("installPath", out var ip)
                        && ip.ValueKind == JsonValueKind.String && ip.GetString() is { Length: > 0 } path)
                    {
                        yield return (p.Name, path);
                        break;
                    }
                }
            }
        }
    }

    /// <summary>Plugins <c>settings.json</c>'s <c>enabledPlugins</c> sets to false.</summary>
    internal static HashSet<string> DisabledPlugins(string settingsFile)
    {
        var off = new HashSet<string>(StringComparer.Ordinal);
        var text = ReadSmallFile(settingsFile, 1024 * 1024);
        if (text is null) return off;
        try
        {
            using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("enabledPlugins", out var enabled) && enabled.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in enabled.EnumerateObject())
                    if (p.Value.ValueKind == JsonValueKind.False) off.Add(p.Name);
            }
        }
        catch (JsonException)
        {
            // Unreadable settings switch nothing off.
        }
        return off;
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>A name segment a command can have: letters, digits, <c>-</c>, <c>_</c>, <c>.</c> — no separators, no spaces.</summary>
    internal static bool IsSafeName(string s) =>
        s.Length is > 0 and <= 64 && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') && s[0] != '.';

    /// <summary>A whole file when it is at most <paramref name="max"/> bytes and not a link; else null.</summary>
    private static string? ReadSmallFile(string path, long max)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.LinkTarget is not null || info.Length > max) return null;
            return File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// The frontmatter's <c>name</c> and <c>description</c>, read from the file's head only. A description that is a
    /// YAML block (<c>|</c> / <c>&gt;</c>) or quoted is taken as its text; anything else in the file is never read.
    /// </summary>
    internal static (string? Name, string? Description) ReadFrontmatter(string path)
    {
        string head;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var buffer = new byte[MaxHeadBytes];
            var read = 0;
            int n;
            while (read < buffer.Length && (n = stream.Read(buffer, read, buffer.Length - read)) > 0) read += n;
            head = Encoding.UTF8.GetString(buffer, 0, read);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, null);
        }
        return ParseFrontmatter(head);
    }

    internal static (string? Name, string? Description) ParseFrontmatter(string head)
    {
        var lines = head.Replace("\r\n", "\n").Split('\n');
        if (lines.Length == 0 || lines[0].TrimEnd() != "---") return (null, null);
        string? name = null, description = null;
        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.TrimEnd() == "---") break;
            if (line.Length == 0 || char.IsWhiteSpace(line[0])) continue;
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            var key = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();
            if (key == "name") name = Unquote(value);
            else if (key == "description")
            {
                if (value is "|" or ">" or "|-" or ">-" or "|+" or ">+" || value.Length == 0)
                {
                    // A block: its indented lines, folded into one.
                    var parts = new List<string>();
                    for (var j = i + 1; j < lines.Length && (lines[j].Length == 0 || char.IsWhiteSpace(lines[j][0])); j++)
                        if (lines[j].Trim() is { Length: > 0 } t) parts.Add(t);
                    value = string.Join(' ', parts);
                }
                description = Unquote(value);
            }
        }
        return (name, OneLine(description));
    }

    private static string Unquote(string v) =>
        v.Length >= 2 && ((v[0] == '"' && v[^1] == '"') || (v[0] == '\'' && v[^1] == '\'')) ? v[1..^1] : v;

    private static string? OneLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var sb = new StringBuilder(text.Length);
        foreach (var c in text) sb.Append(char.IsControl(c) || char.IsWhiteSpace(c) ? ' ' : c);
        var collapsed = string.Join(' ', sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return collapsed.Length <= MaxDescriptionChars ? collapsed : collapsed[..(MaxDescriptionChars - 1)].TrimEnd() + "…";
    }

    /// <summary>One listing's walk: what it found (by name, a later source replacing an earlier one) and its budget.</summary>
    private sealed class Reader
    {
        public readonly Dictionary<string, AgentCommand> Found = new(StringComparer.OrdinalIgnoreCase);
        public bool Truncated;
        private int _files;

        private bool Spend()
        {
            if (_files >= MaxFiles) { Truncated = true; return false; }
            _files++;
            return true;
        }

        /// <summary>Markdown commands: <c>dir/a/b.md</c> is <c>prefix + a:b</c>.</summary>
        public void Commands(string dir, string prefix, string source, bool recurse) => Walk(dir, prefix, source, recurse, 0);

        private void Walk(string dir, string prefix, string source, bool recurse, int depth)
        {
            foreach (var entry in Entries(dir))
            {
                if (entry is FileInfo file && file.Extension.Equals(".md", StringComparison.OrdinalIgnoreCase))
                {
                    var stem = Path.GetFileNameWithoutExtension(file.Name);
                    if (!IsSafeName(stem) || !Spend()) continue;
                    var (_, description) = ReadFrontmatter(file.FullName);
                    Add(prefix + stem, description, source);
                }
                else if (entry is DirectoryInfo sub && recurse && depth + 1 < MaxDepth && IsSafeName(sub.Name))
                {
                    Walk(sub.FullName, prefix + sub.Name + ":", source, recurse, depth + 1);
                }
            }
        }

        /// <summary>Skills: <c>dir/&lt;skill&gt;/SKILL.md</c>, also one level of grouping (<c>dir/&lt;group&gt;/&lt;skill&gt;/SKILL.md</c>).</summary>
        public void Skills(string dir, string prefix, string source) => SkillWalk(dir, prefix, source, 0);

        private void SkillWalk(string dir, string prefix, string source, int depth)
        {
            foreach (var entry in Entries(dir))
            {
                if (entry is not DirectoryInfo sub || !IsSafeName(sub.Name)) continue;
                // A folder named `synced` holds claude.ai's synced skills, which the agent names on its own terms.
                if (depth == 0 && prefix.Length == 0 && sub.Name == "synced") continue;
                var skillFile = Path.Combine(sub.FullName, "SKILL.md");
                var info = new FileInfo(skillFile);
                if (info.Exists && info.LinkTarget is null)
                {
                    if (!Spend()) return;
                    var (name, description) = ReadFrontmatter(skillFile);
                    Add(prefix + (name is { } n && IsSafeName(n) ? n : sub.Name), description, source);
                }
                else if (depth < 1)
                {
                    SkillWalk(sub.FullName, prefix, source, depth + 1);
                }
            }
        }

        private void Add(string name, string? description, string source) =>
            Found[name] = new AgentCommand(name, description, source);

        private IEnumerable<FileSystemInfo> Entries(string dir)
        {
            DirectoryInfo info;
            try
            {
                info = new DirectoryInfo(dir);
                if (!info.Exists || info.LinkTarget is not null) return [];
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return [];
            }
            try
            {
                // Links are skipped, so a loop or a link out of the tree is never followed.
                return info.EnumerateFileSystemInfos()
                    .Where(e => e.LinkTarget is null && !e.Name.StartsWith('.'))
                    .OrderBy(e => e.Name, StringComparer.Ordinal)
                    .Take(MaxFiles + 1)
                    .ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return [];
            }
        }
    }
}
