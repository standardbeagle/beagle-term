using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary>
/// The permission rules an agy of the backlog is started with in a worktree of its own: it runs commands and scripts and edits there
/// unasked, and asks before what is risky. For one session (<c>--settings</c>); no file of agy's is written. A guard and not a sandbox:
/// what a script does is not seen. Measured with agy 1.6.5 on Linux: <c>ask</c> wins over <c>allow</c>; a <c>regex:</c> rule is one
/// pattern for each word, from the first, and says nothing of the words after its last; every part of a <c>&amp;&amp;</c> or a pipe is
/// looked at; what a <c>bash -c</c> is given is one word. A command with <c>$(…)</c>, braces, a redirect to a file or a variable such as PATH in
/// front is NOT taken apart: no rule of several words holds it back, while <c>command(*)</c> allows it. A rule of one pattern is then
/// compared with the whole line. So everything here is said twice: <see cref="RiskyCommands"/> and <see cref="RiskyLine"/>.
/// </summary>
internal static class AgyAutoRules
{
    /// <summary>The user's own settings of agy.</summary>
    internal static string UserSettingsFile =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "antigravity-cli", "settings.json");

    /// <summary>
    /// The settings for <c>--settings</c>. Without <paramref name="auto"/> only the folder is trusted, and agy asks as the user has it set.
    /// So it does when the rules could not be kept: the user's own can't be read, or the folder's name means something in a rule.
    /// </summary>
    internal static string Settings(string folder, bool auto, string? userSettings, bool windows)
    {
        var settings = new JsonObject { ["trustedWorkspaces"] = new JsonArray(folder) };
        if (!auto) return settings.ToJsonString();
        if (windows)
        {
            // agy's documents say a rule there takes a whole command line only, so these would hold nothing back. Its own Auto mode, where
            // it has it; elsewhere it asks.
            settings["agentMode"] = "auto";
            return settings.ToJsonString();
        }
        if (!IsNameable(folder) || UsersOwn(userSettings) is not { } own) return settings.ToJsonString();
        // Not its own Auto mode: that writes in other repositories unasked, and is not to be had where user namespaces are restricted.
        settings["agentMode"] = "";
        settings["permissions"] = new JsonObject
        {
            ["allow"] = Rules(["command(*)", $"read_file({folder})", $"write_file({folder})", .. own.Allow]),
            ["ask"] = Rules([.. RiskyCommands(folder).Select(c => $"command(regex:{c})"), .. RiskyFiles(folder), .. own.Ask.SelectMany(AlsoOfLines)]),
            ["deny"] = Rules(own.Deny.SelectMany(AlsoOfLines)),
        };
        return settings.ToJsonString(new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    /// <summary>Whether an agy in this folder can be given the rules; otherwise it asks each time, and is to be said to.</summary>
    internal static bool CanBeKept(string folder, string? userSettings, bool windows) => windows || IsNameable(folder) && UsersOwn(userSettings) is not null;

    /// <summary>A space parts the words of a rule, and these mean something in one. It is said by letter, so not a very long one.</summary>
    private static bool IsNameable(string folder) =>
        folder.StartsWith('/') && Encoding.UTF8.GetByteCount(folder) <= 150 && !folder.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || "()[]{}*?!,\"'`\\".Contains(c));

    private static JsonArray Rules(IEnumerable<string> rules) => new([.. rules.Distinct(StringComparer.Ordinal).Select(r => (JsonNode)r)]);

    /// <summary>
    /// The user's own rules: agy takes the ones it is started with INSTEAD of those, so what the user has it ask or refuse would be lost.
    /// The commands they allow are allowed already. Null when they can't be read; none when there is no file.
    /// </summary>
    private static (string[] Allow, string[] Ask, string[] Deny)? UsersOwn(string? file)
    {
        if (file is null || !File.Exists(file)) return ([], [], []);
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (!doc.RootElement.TryGetProperty("permissions", out var p) || p.ValueKind == JsonValueKind.Null) return ([], [], []);
            string[] Of(string list) => p.TryGetProperty(list, out var rules) && rules.ValueKind != JsonValueKind.Null
                ? [.. rules.EnumerateArray().Select(r => r.GetString() ?? throw new JsonException())] : [];
            return ([.. Of("allow").Where(r => !r.StartsWith("command(", StringComparison.Ordinal))], Of("ask"), Of("deny"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            ServerLog.Log($"backlog: agy's own settings can't be read ({ex.GetType().Name}); it is started with permission questions");
            return null;
        }
    }

    /// <summary>A rule of the user's about a command, and the same for a line agy does not take apart: with their settings alone it asks about such a line.</summary>
    private static IEnumerable<string> AlsoOfLines(string rule)
    {
        yield return rule;
        const string command = "command(", regex = "regex:";
        if (!rule.StartsWith(command, StringComparison.Ordinal) || !rule.EndsWith(')')) yield break;
        var said = rule[command.Length..^1];
        var isRegex = said.StartsWith(regex, StringComparison.Ordinal);
        var words = (isRegex ? said[regex.Length..] : said).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words is [] or ["*"]) yield break;
        yield return $"command(regex:(?s:{Begins}{string.Join(@"\s+", isRegex ? words : words.Select(w => Regex.Replace(w, "[^\\w/-]", @"\$0")))}{Ends}))";
    }

    /// <summary>Files of the worktree that say what git or an agent runs, and where the user's keys are.</summary>
    private static IEnumerable<string> RiskyFiles(string folder)
    {
        foreach (var f in new[] { ".git", ".husky", ".gemini", ".agents/hooks.json", ".agents/mcp_config.json", ".claude/settings.json", ".claude/settings.local.json", ".claude/hooks", ".mcp.json" })
            yield return $"write_file({folder}/{f})";
        yield return $"read_file({folder}/.env)";
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        foreach (var f in new[] { ".ssh", ".gnupg", ".aws", ".azure", ".kube", ".config/gcloud", ".config/gh", ".netrc", ".npmrc", ".git-credentials" })
            yield return $"read_file({home}/{f})";
    }

    /// <summary>The commands that are asked about in this folder, a pattern for each word.</summary>
    internal static IReadOnlyList<string> RiskyCommands(string folder) => [.. Risky(folder)];

    private static IEnumerable<string> Risky(string folder)
    {
        // A program may be named with its folder.
        static string Program(string names) => $"(.*/)?({names})";
        // The word at any of the first places after the start: a rule can't say "somewhere".
        static IEnumerable<string> Within(int places, string start, string word) =>
            Enumerable.Range(0, places).Select(n => start + string.Concat(Enumerable.Repeat(" .*", n)) + " " + word);

        // Administrator rights.
        yield return Program("sudo|su|doas|pkexec|run0");

        // A push that rewrites or deletes what is there, also behind git's own options, and another folder of hooks.
        const string rewrites = "(--force.*|-[a-zA-Z]*[fd][a-zA-Z]*|[+].*|:.+|--mirror|--delete|--prune)";
        var git = Program("git");
        foreach (var push in Within(4, git + " -.*", "push").Prepend(git + " push"))
            foreach (var r in Within(4, push, rewrites)) yield return r;
        foreach (var r in Within(5, git, "(?i:core[.]hookspath(=.*)?)")) yield return r;

        // Publishing and deploying: of a tool that also looks, only what changes something.
        foreach (var r in Within(3, Program("npm|pnpm|yarn|bun|cargo|poetry|uv"), "(publish|unpublish)")) yield return r;
        yield return Program("dotnet") + " nuget push";
        yield return Program("twine") + " upload";
        yield return Program("python[0-9.]*") + " -m twine upload";
        yield return Program("gem") + " push";
        foreach (var r in Within(5, Program("docker|podman"), "(push|--push)")) yield return r;
        yield return Program("gh") + " release (create|upload|edit|delete)";
        yield return Program("gh") + " repo (delete|edit|archive|rename)";
        yield return Program("gh") + " secret (set|delete|remove)";
        yield return Program("gh") + " auth (token|login|logout|refresh|setup-git)";
        yield return Program("ansible-playbook|vercel|heroku");
        var runners = Program("npx|bunx|pnpm|yarn|npm|bun");
        foreach (var tool in new[] { Program(Tools), $"{runners} ({Tools})", $"{runners} (exec|dlx|x|-.*) ({Tools})" })
            foreach (var r in Within(3, tool, Changes)) yield return r;

        // A recursive delete of what is not in the folder, or of its git.
        const string recursive = "(-[a-zA-Z]*[rR][a-zA-Z]*|--recursive)";
        var elsewhere = $"([~$].*|{Outside(folder)}|(.*/)?[.][.](/.*)?|([.]/)?[.]git(/.*)?)";
        foreach (var start in Within(2, Program("rm"), recursive))
            foreach (var r in Within(3, start, elsewhere)) yield return r;
        foreach (var r in Within(2, Program("rm") + " " + elsewhere, recursive)) yield return r;
        foreach (var ends in new[] { "-delete", "-exec(dir)? (.*/)?rm" })
            foreach (var r in Within(5, Program("find") + " " + elsewhere, ends)) yield return r;

        // Secrets: the user's keys, whatever is done with them, and what shows or sends an .env.
        foreach (var r in Within(4, ".*", Keys)) yield return r;
        const string env = "@?(.*/)?[.]env([.](local|production|prod|staging))?";
        foreach (var r in Within(4, Program("cat|less|more|head|tail|grep|rg|sed|awk|strings|base64|xxd|od|scp|rsync|curl|wc"), env)) yield return r;
        foreach (var r in Within(2, git + " add", env)) yield return r;
        yield return Program("bctl|beaglectl") + " secret run";

        // Lines agy does not take apart, and what a shell is handed.
        var line = RiskyLine(folder);
        yield return line;
        yield return Program("bash|sh|zsh|dash") + " -[a-z]*c " + line;
    }

    /// <summary>Where a command of a line begins: at its start, behind what parts commands or opens a quote, and behind variables and wrappers.</summary>
    private const string Begins = @"(.*[;&|(\n`{'""])?\s*((\w+=\S*|sudo|env|timeout|nohup|nice|time|command|exec|xargs|then|do|else|if|while|!|-\S+|\d\S*)\s+)*(\S*/)?";
    /// <summary>Behind a word that ends there.</summary>
    private const string Ends = @"([\s;&|()<>`'""}].*)?";

    /// <summary>The same as the other rules, as one pattern for a whole line: no word is counted here.</summary>
    internal static string RiskyLine(string folder)
    {
        // Other words of the same command. A redirect ends them: its target is no argument.
        const string words = @"\s([^;&|<>\n]*\s)?";
        var elsewhere = $@"['""]?([~$]\S*|{Outside(folder)}|(\S*/)?[.][.](/\S*)?|([.]/)?[.]git(/\S*)?)['""]?";
        const string recursive = @"(-[a-zA-Z]*[rR][a-zA-Z]*|--recursive)";
        string[] commands =
        [
            "(sudo|su|doas|pkexec|run0)" + Ends,
            $"git{words}push{words}(--force|-[a-zA-Z]*[fd]|[+]|:|--mirror|--delete|--prune).*",
            @"git\s[^;&|\n]*(?i:core[.]hookspath).*",
            $"(npm|pnpm|yarn|bun|cargo|poetry|uv){words}(publish|unpublish){Ends}",
            $@"(dotnet\s+nuget\s+push|(python[0-9.]*\s+-m\s+)?twine\s+upload|gem\s+push|(docker|podman){words}(push|--push)){Ends}",
            $@"gh\s+(release\s+(create|upload|edit|delete)|repo\s+(delete|edit|archive|rename)|secret\s+(set|delete|remove)|auth\s+(token|login|logout|refresh|setup-git)){Ends}",
            "(ansible-playbook|vercel|heroku)" + Ends,
            $"((npx|bunx|pnpm|yarn|npm|bun){words})?({Tools}){words}{Changes}{Ends}",
            $"rm{words}({recursive}{words}{elsewhere}|{elsewhere}{words}{recursive}){Ends}",
            $@"find\s+{elsewhere}\s([^;&|\n]*\s)?(-delete|-exec(dir)?\s+(\S*/)?rm){Ends}",
            $@"(cat|less|more|head|tail|grep|rg|sed|awk|strings|base64|xxd|od|scp|rsync|curl|wc|git\s+add){words}@?(\S*/)?[.]env([.](local|production|prod|staging))?{Ends}",
            $@"(bctl|beaglectl)\s+secret\s+run{Ends}",
        ];
        return $@"(?s:{Begins}({string.Join('|', commands)})|(.*[\s'""=@:<])?{Keys}{Ends})";
    }

    private const string Tools = "kubectl|helm|terraform|tofu|pulumi|netlify|wrangler|flyctl|fly|firebase|gcloud|aws|az|vercel";
    private const string Changes = "(deploy|apply|create|delete|replace|patch|edit|scale|rollout|drain|exec|install|upgrade|uninstall|rollback|destroy|import|up|publish)";
    /// <summary>The user's keys. An <c>.npmrc</c> and the like only where it is not the project's.</summary>
    private const string Keys = @"((\S*/)?([.]git-credentials|[.]netrc|id_(rsa|ed25519|ecdsa)|[.](ssh|gnupg|aws)(/\S*)?)|(~|[$/]\S*)/[.](npmrc|kube/\S*|azure/\S*|config/(gh|gcloud)/\S*))";

    /// <summary>
    /// An absolute path that is not inside the folder: the folder itself and its git are not either. agy's patterns can't say "not", so
    /// it is said letter by letter: another letter here, or this one and then the same of the rest.
    /// </summary>
    private static string Outside(string folder)
    {
        var rest = @"(/*|/+[.]git(/\S*)?|[^/\s]\S*)?";
        foreach (var c in folder.TrimEnd('/').Reverse().SkipLast(1))
        {
            var letter = c is '^' or '-' or '\\' or ']' ? "\\" + c : c.ToString();
            var plain = char.IsLetterOrDigit(c) || c is '/' or '-' or '_' ? c.ToString() : $"[{letter}]";
            rest = $@"([^{letter}\s]\S*|{plain}{rest})?";
        }
        return "/" + rest;
    }
}
