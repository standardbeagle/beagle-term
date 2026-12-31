using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using BeagleTerm.Utilities;

namespace BeagleTerm.Acp;

/// <summary>
/// Has opencode ask. Its own default is to run commands and change files unasked, so BeagleTerm starts it with rules
/// that ask, below every rule of the user's: what the user allows or denies in opencode's configuration stays as it is.
///
/// <para>
/// Read from opencode 1.19.6 (docs/design/opencode-channel/spec.md). The LAST rule that matches a tool and its input
/// decides, an agent's rules come after the general ones, and configurations are merged key by key, a new key going last.
/// So a rule of ours cannot be put in front of the user's. Ours go last, and after them every rule of the user's once more,
/// in its own order: whatever one of theirs decided, it still decides. A key that is there already would keep its old place,
/// so it is spelled another way that matches the same name (<c>?ash</c>, <c>notes_**</c>).
/// </para>
/// </summary>
public static class OpencodeRules
{
    public const string ContentVariable = "OPENCODE_CONFIG_CONTENT";

    /// <summary>What the chat names as acting unasked when opencode's configuration could not be read.</summary>
    public const string Unread = "opencode's own rules";

    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(15);
    private const long MaxConfigBytes = 4 * 1024 * 1024;
    /// <summary>A longer variable is refused with the whole launch: Linux takes 128 KiB, Windows 32,767 characters.</summary>
    internal static int MaxContentBytes => OperatingSystem.IsWindows() ? 32_000 : 128_000;

    /// <summary>The tools that act. <c>task</c> starts a helper, whose own requests opencode shows to no client.</summary>
    private static readonly string[] Tools = ["bash", "edit", "webfetch", "websearch", "task"];

    /// <summary>opencode's own agents that the user does not talk to: a rule that asks would leave them waiting for ever.</summary>
    private static readonly string[] Helpers = ["general", "explore", "compaction", "title", "summary"];

    /// <summary>
    /// The configuration to start opencode with (<see cref="ContentVariable"/>), or null when its own could not be read.
    /// Asks the program itself, in the chat's directory and environment: only it knows every place it reads rules from.
    /// The answer can hold keys of model providers, so nothing of it is logged.
    /// </summary>
    internal static async Task<string?> ReadAsync(string command, string cwd, IReadOnlyDictionary<string, string> environment,
        IEnumerable<string> mcpServers, Action<string>? logger, CancellationToken ct)
    {
        try
        {
            var program = AgentExecutableResolver.Resolve(command, logger);
            if (AgentStandIns.Current.Refuse(program) is not null) return null;      // the launch says so itself
            var run = await ProcessRunner.RunCappedAsync(LaunchDirectory.Program(program), ["debug", "config"], ct, new ProcessRunner.Options
            {
                WorkingDirectory = cwd, Timeout = ReadTimeout, MaxOutputBytes = MaxConfigBytes, Environment = environment,
                // The chat's environment replaces this process's own, here as at the launch.
                WithoutEnvironment = [.. new System.Diagnostics.ProcessStartInfo().Environment.Keys.Where(name => !environment.ContainsKey(name))],
                OutputEncoding = System.Text.Encoding.UTF8, NullStandardInput = true,
            }).ConfigureAwait(false);
            if (run is { ExitCode: 0, TimedOut: false }
                && Compose(run.Stdout, environment.GetValueOrDefault(ContentVariable), mcpServers) is { } content) return content;
            logger?.Invoke($"[ACP] opencode's configuration could not be read (exit {run.ExitCode}, timed out: {run.TimedOut})");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger?.Invoke($"[ACP] opencode's configuration could not be read: {ex.GetType().Name}");
        }
        return null;
    }

    /// <summary>
    /// <paramref name="own"/> (what <see cref="ContentVariable"/> already holds) with the rules that ask, for every agent
    /// the user can talk to. <paramref name="resolved"/> is opencode's whole configuration. Null when either is unreadable, or
    /// the rules cannot be written so that the user's all hold, or not within <see cref="MaxContentBytes"/>.
    /// </summary>
    public static string? Compose(string resolved, string? own, IEnumerable<string>? mcpServers = null)
    {
        JsonObject config, content;
        try
        {
            if (Parse(resolved) is not { } c || Parse(string.IsNullOrWhiteSpace(own) ? "{}" : own) is not { } o) return null;
            (config, content) = (c, o);
        }
        catch (JsonException) { return null; }

        var configured = config["agent"] as JsonObject ?? [];
        var names = new[] { "build", "plan" }.Concat(configured
            .Where(a => !Helpers.Contains(a.Key) && Text((a.Value as JsonObject)?["mode"]) != "subagent").Select(a => a.Key)).Distinct().ToList();
        var servers = (config["mcp"] as JsonObject ?? []).Select(s => s.Key).Concat(mcpServers ?? []).Distinct().ToList();

        var agents = Child(content, "agent");
        foreach (var name in names)
        {
            var agent = configured[name] as JsonObject;
            var ours = Permission(Child(agents, name));
            var general = Rules(config["permission"]);
            var theirs = Rules(agent?["permission"]);
            var taken = theirs.Select(r => r.Key).Concat(ours.Select(r => r.Key)).ToHashSet(StringComparer.Ordinal);
            var known = general.Concat(theirs).Select(r => r.Key).Concat(Tools).Where(k => !k.Contains('*')).ToList();

            bool Add(string key, JsonNode rule, bool asItIs = false)
            {
                if (Spelling(key, asItIs, taken, known) is not { } spelled) return false;
                taken.Add(spelled);
                ours[spelled] = rule;
                return true;
            }

            var written = true;
            // Plan mode changes no file but its plan, and that is stricter than asking.
            foreach (var tool in Tools.Where(tool => name != "plan" || tool != "edit"))
                written &= Add(tool, name == "plan" && tool == "task" ? new JsonObject { ["*"] = "ask", ["general"] = "deny" } : "ask");
            // An MCP server's tools are <server>_<tool>.
            foreach (var server in servers) written &= Add(Regex.Replace(server, "[^a-zA-Z0-9_-]", "_") + "_*", "ask");
            foreach (var (key, rule) in general) written &= Add(key, rule.DeepClone(), asItIs: true);
            foreach (var (key, rule) in theirs) written &= Add(key, rule.DeepClone());
            // As a helper it would ask nobody and wait for ever, so it is the user's to talk to and no agent's to start.
            var both = new JsonObject();
            foreach (var other in names.Where(n => IsHelperToo(n, configured[n] as JsonObject) && !Denied([.. general, .. theirs], "task", n))) both[other] = "deny";
            if (both.Count > 0) written &= Add("task", both);
            if (!written) return null;
        }
        var composed = content.ToJsonString();
        return System.Text.Encoding.UTF8.GetByteCount(composed) <= MaxContentBytes ? composed : null;
    }

    /// <summary>An agent of the user's is both unless its mode says otherwise; opencode's own two are not.</summary>
    private static bool IsHelperToo(string name, JsonObject? agent) =>
        Text(agent?["mode"]) is { } mode ? mode == "all" : name is not ("build" or "plan");

    /// <summary>A key that is free and matches what <paramref name="key"/> does, and no other tool we know of; null when there is none.</summary>
    private static string? Spelling(string key, bool asItIs, HashSet<string> taken, List<string> known)
    {
        if (asItIs && !taken.Contains(key)) return key;
        if (key.IndexOf('*') is >= 0 and var star)
        {
            do key = key.Insert(star, "*"); while (taken.Contains(key));
            return key;
        }
        // The first character before the others: tools of one server often differ in their last.
        return Enumerable.Range(0, key.Length).Select(i => key[..i] + "?" + key[(i + 1)..])
            .FirstOrDefault(s => !taken.Contains(s) && known.All(k => k == key || !Matches(k, s)));
    }

    private static bool Denied(IEnumerable<(string Key, JsonNode Rule)> rules, string tool, string input) =>
        rules.Where(r => Matches(tool, r.Key))
            .SelectMany(r => r.Rule is JsonObject patterns ? patterns.Select(p => (Pattern: p.Key, Action: Text(p.Value))) : [(Pattern: "*", Action: Text(r.Rule))])
            .LastOrDefault(r => Matches(input, r.Pattern)).Action == "deny";

    private static JsonObject? Parse(string json) =>
        JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject;

    private static JsonObject Child(JsonObject of, string key)
    {
        if (of[key] is JsonObject child) return child;
        var made = new JsonObject();
        of[key] = made;
        return made;
    }

    /// <summary>An agent's rules, as an object: opencode reads a bare word as the rule for every tool.</summary>
    private static JsonObject Permission(JsonObject agent)
    {
        if (Text(agent["permission"]) is { } every) agent["permission"] = new JsonObject { ["*"] = every };
        return Child(agent, "permission");
    }

    /// <summary>As opencode reads them, in their order: a word for the whole tool, or patterns; a bare word is for every tool.</summary>
    private static List<(string Key, JsonNode Rule)> Rules(JsonNode? permission) =>
        Text(permission) is not null ? [("*", permission!)]
            : [.. (permission as JsonObject ?? []).Where(r => r.Value is JsonObject || Text(r.Value) is not null).Select(r => (r.Key, r.Value!))];

    private static bool Matches(string tool, string rule) =>
        Regex.IsMatch(tool, "^" + Regex.Escape(rule).Replace("\\*", ".*").Replace("\\?", ".") + "$", RegexOptions.Singleline);

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
