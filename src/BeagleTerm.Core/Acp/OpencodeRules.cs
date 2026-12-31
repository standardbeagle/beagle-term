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
/// So a rule of ours cannot be put in front of the user's. It goes last, under a key nobody else uses (<c>bash*</c>:
/// opencode matches the tool's name by wildcard too), followed there by the user's own rules for the tool.
/// </para>
/// </summary>
public static class OpencodeRules
{
    public const string ContentVariable = "OPENCODE_CONFIG_CONTENT";

    /// <summary>What the chat names as acting unasked when opencode's configuration could not be read.</summary>
    public const string Unread = "opencode's own rules";

    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(15);
    private const long MaxConfigBytes = 4 * 1024 * 1024;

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
    /// the user can talk to. <paramref name="resolved"/> is opencode's whole configuration. Null when either is unreadable.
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
            .Where(a => !Helpers.Contains(a.Key) && Text((a.Value as JsonObject)?["mode"]) != "subagent").Select(a => a.Key)).Distinct();
        var servers = (config["mcp"] as JsonObject ?? []).Select(s => s.Key).Concat(mcpServers ?? []).Distinct().ToList();

        var agents = Child(content, "agent");
        foreach (var name in names)
        {
            var user = Rules(config["permission"]).Concat(Rules((configured[name] as JsonObject)?["permission"])).ToList();
            var ours = Child(Child(agents, name), "permission");
            foreach (var tool in Tools)
            {
                // Plan mode changes no file but its plan, and that is stricter than asking.
                if (name == "plan" && tool == "edit") continue;
                var rules = new List<(string Pattern, string Action)> { ("*", "ask") };
                if (name == "plan" && tool == "task") rules.Add(("general", "deny"));
                rules.AddRange(user.Where(r => Matches(tool, r.Tool)).Select(r => (r.Pattern, r.Action)));
                ours[tool + "*"] = Ordered(rules);
            }
            foreach (var server in servers)
            {
                // Its tools are <server>_<tool>. A rule for one of them is kept when it denies; the rest of them ask.
                var prefix = Regex.Replace(server, "[^a-zA-Z0-9_-]", "_") + "_";
                var all = user.Where(r => r.Tool.EndsWith('*') && Matches(prefix, r.Tool)).Select(r => (r.Pattern, r.Action));
                ours[prefix + "**"] = Ordered([("*", "ask"), .. all]);
                foreach (var one in user.Where(r => r.Action == "deny" && r.Tool.StartsWith(prefix, StringComparison.Ordinal) && !Matches(prefix, r.Tool)).GroupBy(r => r.Tool))
                    ours[one.Key + "*"] = Ordered(one.Select(r => (r.Pattern, r.Action)));
            }
        }
        return content.ToJsonString();
    }

    private static JsonObject? Parse(string json) =>
        JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject;

    private static JsonObject Child(JsonObject of, string key)
    {
        if (of[key] is JsonObject child) return child;
        var made = new JsonObject();
        of[key] = made;
        return made;
    }

    /// <summary>As opencode reads them: a word for the whole tool, or patterns in their order; a bare word is for every tool.</summary>
    private static IEnumerable<(string Tool, string Pattern, string Action)> Rules(JsonNode? permission)
    {
        if (Text(permission) is { } every) return [("*", "*", every)];
        return (permission as JsonObject ?? []).SelectMany(tool => tool.Value is JsonObject patterns
            ? patterns.Where(p => Text(p.Value) is not null).Select(p => (tool.Key, p.Key, Text(p.Value)!))
            : Text(tool.Value) is { } action ? [(tool.Key, "*", action)] : []);
    }

    /// <summary>One key per pattern, standing where it was said last: only the last one counts.</summary>
    private static JsonObject Ordered(IEnumerable<(string Pattern, string Action)> rules)
    {
        var ordered = new JsonObject();
        foreach (var (pattern, action) in rules)
        {
            ordered.Remove(pattern);
            ordered[pattern] = action;
        }
        return ordered;
    }

    private static bool Matches(string tool, string rule) =>
        Regex.IsMatch(tool, "^" + Regex.Escape(rule).Replace("\\*", ".*").Replace("\\?", ".") + "$", RegexOptions.Singleline);

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
