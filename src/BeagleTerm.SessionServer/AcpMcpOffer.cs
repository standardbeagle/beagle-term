using System.Text.Json;
using System.Text.RegularExpressions;
using BeagleTerm.Acp;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Which MCP servers an <c>/acp</c> agent is offered at <c>session/new</c> / <c>session/load</c>
/// (docs/features/acp-mcp-servers.md). Decided HERE, on the host that runs the agent: the window passes the facts
/// it holds (the user's switch and the servers listed in Settings, <c>acp.create {mcp}</c>) and decides nothing.
///
/// <list type="bullet">
/// <item><b>BeagleTerm's own server</b>, always, as stdio: <c>beaglectl mcp</c> from this install, with the chat's
/// own identity (<see cref="AgentChatCallers"/>) and this daemon's socket — what a terminal's agent gets through
/// <see cref="AgentPluginEnvironment"/>. Off with <c>BEAGLE_AGENT_PLUGIN=off</c> (the daemon's environment, the
/// same switch as a terminal's), with <c>mcp.beagleterm: false</c> (the Settings switch), for an agent whose own
/// configuration already registers it (<see cref="AcpAgentDefinition.SkipBeagleMcp"/>), or when this install has no
/// <c>beaglectl</c>.</item>
/// <item><b>The user's servers</b>, only those listed in Settings. Their environment and headers come from
/// BeagleTerm secrets BY NAME, resolved from this daemon's own leases (<see cref="Secrets.SecretLeaseCache"/>) —
/// a value never crosses the wire from the window and is never stored in settings, logged or journaled. A server
/// whose secret this host does not hold is withheld (and the chat says so), never started without its key.</item>
/// </list>
/// The capability filter (an http server only to an agent that said it can reach one) is the Core's
/// (<see cref="AcpMcpServers.ForAgent"/>): it needs the agent's <c>initialize</c> answer.
/// </summary>
internal static partial class AcpMcpOffer
{
    /// <summary>The name BeagleTerm's own server is offered under; reserved, a user server may not take it.</summary>
    public const string BeagleTermServerName = "beagleterm";

    public const int MaxUserServers = 16;
    public const int MaxArgs = 64;
    public const int MaxArgChars = 4096;
    public const int MaxCommandChars = 1024;
    public const int MaxUrlChars = 2048;
    public const int MaxHeaders = 16;

    /// <summary>Why a user server was not offered.</summary>
    public const string SecretNotHeld = "secret-not-held";
    public const string SecretConflict = "secret-conflict";

    internal sealed record Result(IReadOnlyList<AcpMcpServer> Servers, IReadOnlyList<AcpMcpWithheld> Withheld);

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_.-]{0,63}$")]
    private static partial Regex NamePattern();

    [GeneratedRegex("^[A-Za-z0-9!#$%&'*+.^_`|~-]{1,128}$")]
    private static partial Regex HeaderNamePattern();

    /// <summary>The tool directory's <c>beaglectl</c>, or null when this install has none.</summary>
    internal static string? BeaglectlPath(string toolDirectory)
    {
        if (string.IsNullOrEmpty(toolDirectory)) return null;
        var path = Path.Combine(toolDirectory, OperatingSystem.IsWindows() ? "beaglectl.exe" : "beaglectl");
        return File.Exists(path) ? Path.GetFullPath(path) : null;
    }

    /// <summary>Whether the daemon's environment switched the agent plugin off (<c>BEAGLE_AGENT_PLUGIN=off</c>).</summary>
    internal static bool SwitchedOff(Func<string, string?> env) =>
        string.Equals(env(AgentPluginEnvironment.OptOutVar)?.Trim(), "off", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Validates <paramref name="mcp"/> (the request's facts) and builds the offer. Throws
    /// <see cref="ArgumentException"/> with a client-safe message for a malformed request. <paramref name="token"/>
    /// is called only when BeagleTerm's server is offered, so a chat that gets none is minted nothing.
    /// </summary>
    internal static Result Build(string callerId, JsonElement? mcp, Func<string> token, string toolDirectory,
        Secrets.SecretLeaseCache secrets, Func<string, string?>? environment = null, string? daemonSocket = null,
        AcpAgentDefinition? agent = null)
    {
        environment ??= Environment.GetEnvironmentVariable;
        var servers = new List<AcpMcpServer>();
        var withheld = new List<AcpMcpWithheld>();
        if (mcp is { } m && m.ValueKind is not (JsonValueKind.Object or JsonValueKind.Null or JsonValueKind.Undefined))
            throw new ArgumentException("mcp must be an object");
        var facts = mcp is { ValueKind: JsonValueKind.Object } o ? o : (JsonElement?)null;

        var wantOwn = facts is not { } f || !f.TryGetProperty("beagleterm", out var own) || own.ValueKind != JsonValueKind.False;
        if (wantOwn && agent?.SkipBeagleMcp != true && !SwitchedOff(environment) && BeaglectlPath(toolDirectory) is { } beaglectl)
        {
            var env = new List<AcpNameValue>
            {
                new(SessionManagerInstance.ProcessIdEnvVar, callerId),
                new(ProcessTokens.EnvVar, token()),
            };
            if (!string.IsNullOrEmpty(daemonSocket)) env.Add(new(PtyEnvironment.DaemonSocketEnvVar, daemonSocket));
            // The instance this daemon serves, so a discovery fallback finds this daemon and not the default one.
            if (environment(BeagleTermPaths.InstanceVariable) is { Length: > 0 } instance)
                env.Add(new(BeagleTermPaths.InstanceVariable, instance));
            servers.Add(new AcpMcpServer(BeagleTermServerName, AcpMcpTransport.Stdio)
            {
                Command = beaglectl,
                Args = ["mcp"],
                Env = env,
            });
        }

        if (facts is { } g && g.TryGetProperty("servers", out var list) && list.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
        {
            if (list.ValueKind != JsonValueKind.Array) throw new ArgumentException("mcp.servers must be an array");
            if (list.GetArrayLength() > MaxUserServers) throw new ArgumentException($"mcp.servers holds at most {MaxUserServers} servers");
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { BeagleTermServerName };
            foreach (var item in list.EnumerateArray())
            {
                var (server, missing) = ParseUserServer(item, secrets);
                if (!names.Add(server.Name))
                    throw new ArgumentException($"mcp.servers: the name '{server.Name}' is used twice or is reserved");
                if (missing is not null) withheld.Add(missing);
                else servers.Add(server);
            }
        }
        return new Result(servers, withheld);
    }

    private static (AcpMcpServer Server, AcpMcpWithheld? Withheld) ParseUserServer(JsonElement item, Secrets.SecretLeaseCache secrets)
    {
        if (item.ValueKind != JsonValueKind.Object) throw new ArgumentException("each of mcp.servers is an object");
        var name = Str(item, "name");
        if (name is null || !NamePattern().IsMatch(name))
            throw new ArgumentException("an MCP server's name is 1-64 letters, digits, '.', '_' or '-'");
        var transport = AcpMcpServers.ParseTransport(Str(item, "type"))
            ?? throw new ArgumentException($"MCP server '{name}': type is stdio, http or sse");

        // Every secret it names, resolved on THIS host. Missing or contested: withheld, never started without it.
        var secretNames = new List<string>();
        if (transport == AcpMcpTransport.Stdio)
            secretNames.AddRange(Strings(item, "secrets", Secrets.SecretRules.MaxScopes, name)
                .Select(s => Secrets.SecretRules.IsValidName(s) ? s : throw new ArgumentException($"MCP server '{name}': secrets are secret names")));
        var headerSpecs = new List<(string Header, string Secret, string Prefix)>();
        if (transport != AcpMcpTransport.Stdio && item.TryGetProperty("headers", out var hs) && hs.ValueKind != JsonValueKind.Null)
        {
            if (hs.ValueKind != JsonValueKind.Array || hs.GetArrayLength() > MaxHeaders)
                throw new ArgumentException($"MCP server '{name}': headers is a list of at most {MaxHeaders}");
            foreach (var h in hs.EnumerateArray())
            {
                var header = h.ValueKind == JsonValueKind.Object ? Str(h, "name") : null;
                var secret = h.ValueKind == JsonValueKind.Object ? Str(h, "secret") : null;
                var prefix = h.ValueKind == JsonValueKind.Object ? Str(h, "prefix") ?? "" : "";
                if (header is null || !HeaderNamePattern().IsMatch(header) || !Secrets.SecretRules.IsValidName(secret)
                    || prefix.Length > 64 || prefix.Any(char.IsControl))
                    throw new ArgumentException($"MCP server '{name}': each header is {{name, secret, prefix?}}, its value a secret");
                headerSpecs.Add((header, secret!, prefix));
                secretNames.Add(secret!);
            }
        }

        var (found, missingNames, conflicts) = secrets.Resolve(secretNames);
        AcpMcpWithheld? withheld = conflicts.Count > 0 ? new(name, SecretConflict)
            : missingNames.Count > 0 ? new(name, $"{SecretNotHeld}: {string.Join(", ", missingNames)}")
            : null;
        string? ValueOf(string secretName) =>
            found.FirstOrDefault(l => l.Name == secretName || l.Variables.Contains(secretName, StringComparer.Ordinal))?.Value;

        if (transport == AcpMcpTransport.Stdio)
        {
            var command = Str(item, "command");
            if (string.IsNullOrWhiteSpace(command) || command.Length > MaxCommandChars || command.Contains('\0'))
                throw new ArgumentException($"MCP server '{name}': command is required");
            var args = Strings(item, "args", MaxArgs, name);
            var env = new List<AcpNameValue>();
            if (withheld is null)
                foreach (var lease in found)
                    foreach (var variable in lease.Variables)
                        env.Add(new(variable, lease.Value));
            // The spec asks for an absolute path; a bare name is found the way an agent command is (the user's PATH).
            var resolved = Path.IsPathRooted(command) ? command : AgentExecutableResolver.Resolve(command);
            return (new AcpMcpServer(name, transport) { Command = resolved, Args = args, Env = env }, withheld);
        }

        var url = Str(item, "url");
        if (url is null || url.Length > MaxUrlChars || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException($"MCP server '{name}': url is an http(s) address");
        var headers = withheld is null
            ? headerSpecs.Select(h => new AcpNameValue(h.Header, h.Prefix + ValueOf(h.Secret))).ToList()
            : [];
        return (new AcpMcpServer(name, transport) { Url = url, Headers = headers }, withheld);
    }

    private static string? Str(JsonElement o, string name) =>
        o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static List<string> Strings(JsonElement o, string prop, int max, string server)
    {
        var result = new List<string>();
        if (!o.TryGetProperty(prop, out var v) || v.ValueKind == JsonValueKind.Null) return result;
        if (v.ValueKind != JsonValueKind.Array || v.GetArrayLength() > max)
            throw new ArgumentException($"MCP server '{server}': {prop} is a list of at most {max} strings");
        foreach (var e in v.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.String || e.GetString() is not { } s || s.Length > MaxArgChars || s.Contains('\0'))
                throw new ArgumentException($"MCP server '{server}': {prop} is a list of strings");
            result.Add(s);
        }
        return result;
    }
}
