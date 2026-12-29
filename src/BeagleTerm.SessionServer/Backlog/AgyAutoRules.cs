using System.Text.Json;
using System.Text.Json.Nodes;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary>
/// The permission rules an agy of the backlog is started with in a worktree of its own: it runs commands and scripts and edits there
/// unasked, and asks before what is risky. For one session (<c>--settings</c>); no file of agy's is written. A guard and not a sandbox:
/// what a script does is not seen. Measured with agy 1.6.5 on Linux: <c>ask</c> wins over <c>allow</c>; a <c>regex:</c> rule is one
/// pattern for each word, from the first, and says nothing of the words after its last; every part of a <c>&amp;&amp;</c> or a pipe is
/// looked at; what a <c>bash -c</c> is given is one word; a redirect is not seen.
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
        if (folder.Any(c => char.IsControl(c) || "()[]{}*?!,\"'`\\".Contains(c)) || UsersOwn(userSettings) is not { } own) return settings.ToJsonString();
        // Not its own Auto mode: that writes in other repositories unasked, and is not to be had where user namespaces are restricted.
        settings["agentMode"] = "";
        settings["permissions"] = new JsonObject
        {
            ["allow"] = Rules(["command(*)", $"read_file({folder})", $"write_file({folder})", .. own.Allow]),
            ["ask"] = Rules([.. RiskyCommands.Select(c => $"command(regex:{c})"), .. RiskyFiles(folder), .. own.Ask]),
            ["deny"] = Rules(own.Deny),
        };
        return settings.ToJsonString();
    }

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

    /// <summary>The commands that are asked about, a pattern for each word.</summary>
    internal static readonly string[] RiskyCommands = [.. Risky()];

    private static IEnumerable<string> Risky()
    {
        // A program may be named with its folder.
        static string Program(string names) => $"(.*/)?({names})";
        // The word at any of the first places after the start: a rule can't say "somewhere".
        static IEnumerable<string> Within(int places, string start, string word) =>
            Enumerable.Range(0, places).Select(n => start + string.Concat(Enumerable.Repeat(" .*", n)) + " " + word);

        // Administrator rights.
        yield return Program("sudo|su|doas|pkexec|run0");

        // A push that rewrites or deletes what is there, and another folder of hooks.
        const string rewrites = "(--force.*|-[a-zA-Z]*[fd][a-zA-Z]*|[+].*|:.+|--mirror|--delete|--prune)";
        foreach (var git in new[] { Program("git"), Program("git") + " -[cC] .*" })
        {
            foreach (var r in Within(5, git + " push", rewrites)) yield return r;
            foreach (var r in Within(3, git + " config", "(?i:core[.]hookspath)")) yield return r;
        }

        // Publishing and deploying.
        foreach (var r in Within(3, Program("npm|pnpm|yarn|bun|cargo|poetry|uv"), "(publish|unpublish)")) yield return r;
        yield return Program("dotnet") + " nuget push";
        yield return Program("twine") + " upload";
        yield return Program("gem|docker|podman") + " push";
        yield return Program("gh") + " release (create|upload|edit|delete)";
        yield return Program("gh") + " repo (delete|edit|archive|rename)";
        yield return Program("gh") + " (secret|auth|ssh-key|gpg-key)";
        yield return Program("kubectl|helm|terraform|tofu|pulumi|ansible-playbook|vercel|netlify|wrangler|flyctl|fly|firebase|heroku");

        // A recursive delete of what is not named from inside the folder.
        const string recursive = "(-[a-zA-Z]*[rR][a-zA-Z]*|--recursive)", elsewhere = "([/~$].*|(.*/)?[.][.](/.*)?)";
        foreach (var start in Within(3, Program("rm"), recursive))
            foreach (var r in Within(4, start, elsewhere)) yield return r;
        foreach (var start in Within(3, Program("rm"), elsewhere))
            foreach (var r in Within(2, start, recursive)) yield return r;
        foreach (var r in Within(7, Program("find") + " " + elsewhere, "-delete")) yield return r;

        // Secrets.
        const string secret = "(.*/)?([.]env([.](local|production|prod|staging))?|[.]netrc|[.]git-credentials|id_(rsa|ed25519|ecdsa)|[.](ssh|gnupg|aws)(/.*)?)";
        foreach (var r in Within(4, ".*", secret)) yield return r;
        yield return Program("bctl|beaglectl") + " secret run";

        // The plainest of these, handed to a shell as one word.
        yield return Program("bash|sh|zsh|dash") + @" -[a-z]*c (?s:.*\b(sudo|doas|pkexec)\s.*|.*\bgit\s[^;&|]*\bpush(\s[^;&|]*)?\s(--force|--mirror|--delete|-[a-zA-Z]*[fd]|[+]).*)";
    }
}
