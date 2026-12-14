using System.Text.Json;

namespace BeagleTerm.Acp;

/// <summary>How an MCP server is reached (ACP <c>session/new</c> <c>mcpServers</c>).</summary>
public enum AcpMcpTransport
{
    /// <summary>The agent starts it and speaks MCP over its stdio. Every ACP agent must support it.</summary>
    Stdio,
    /// <summary>Streamable HTTP. Only for an agent that advertised <c>mcpCapabilities.http</c>.</summary>
    Http,
    /// <summary>Server-sent events (deprecated by MCP). Only for an agent that advertised <c>mcpCapabilities.sse</c>.</summary>
    Sse,
}

/// <summary>A <c>{name, value}</c> pair of an MCP server's <c>env</c> or <c>headers</c>.</summary>
public sealed record AcpNameValue(string Name, string Value);

/// <summary>
/// One MCP server offered to an ACP agent. Holds VALUES — a process token, a secret — once the daemon has resolved
/// them, so it is never logged, journaled or serialized anywhere but onto the agent's own stdin
/// (<see cref="AcpMcpServers.Wire"/>). <see cref="ToString"/> names only the server and its transport.
/// </summary>
public sealed record AcpMcpServer(string Name, AcpMcpTransport Transport)
{
    /// <summary>stdio: the program (an absolute path, per the spec).</summary>
    public string? Command { get; init; }
    public IReadOnlyList<string> Args { get; init; } = [];
    public IReadOnlyList<AcpNameValue> Env { get; init; } = [];
    /// <summary>http/sse: the endpoint.</summary>
    public string? Url { get; init; }
    public IReadOnlyList<AcpNameValue> Headers { get; init; } = [];

    public override string ToString() => $"{Name} ({AcpMcpServers.TransportName(Transport)})";
}

/// <summary>What an agent said at <c>initialize</c> about MCP transports beyond stdio (<c>agentCapabilities.mcpCapabilities</c>).</summary>
public sealed record AcpMcpCapabilities(bool Http, bool Sse)
{
    public static readonly AcpMcpCapabilities StdioOnly = new(false, false);

    /// <summary>Read from an <c>initialize</c> result. Anything absent or not <c>true</c> is "not supported", as the spec says.</summary>
    public static AcpMcpCapabilities From(JsonElement initializeResult)
    {
        if (initializeResult.ValueKind != JsonValueKind.Object
            || !initializeResult.TryGetProperty("agentCapabilities", out var caps) || caps.ValueKind != JsonValueKind.Object
            || !caps.TryGetProperty("mcpCapabilities", out var mcp) || mcp.ValueKind != JsonValueKind.Object)
            return StdioOnly;
        static bool Flag(JsonElement o, string n) => o.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.True;
        return new AcpMcpCapabilities(Flag(mcp, "http"), Flag(mcp, "sse"));
    }

    public bool Supports(AcpMcpTransport transport) => transport switch
    {
        AcpMcpTransport.Stdio => true,
        AcpMcpTransport.Http => Http,
        AcpMcpTransport.Sse => Sse,
        _ => false,
    };
}

/// <summary>A server not offered to the agent, and why (names only: never a value).</summary>
public sealed record AcpMcpWithheld(string Name, string Reason);

/// <summary>
/// The one place that decides which of the offered MCP servers an agent is given, and how they are written on the
/// wire. The spec makes stdio mandatory for every agent and http/sse optional per <see cref="AcpMcpCapabilities"/>,
/// so an http server sent to an agent that never said it can reach one is withheld — never sent and left to fail
/// inside the agent.
/// </summary>
public static class AcpMcpServers
{
    /// <summary>The reason a server is withheld for its transport.</summary>
    public const string TransportUnsupported = "transport-unsupported";

    public static string TransportName(AcpMcpTransport t) => t switch
    {
        AcpMcpTransport.Http => "http",
        AcpMcpTransport.Sse => "sse",
        _ => "stdio",
    };

    public static AcpMcpTransport? ParseTransport(string? s) => s?.Trim().ToLowerInvariant() switch
    {
        null or "" or "stdio" => AcpMcpTransport.Stdio,
        "http" => AcpMcpTransport.Http,
        "sse" => AcpMcpTransport.Sse,
        _ => null,
    };

    /// <summary>The servers <paramref name="caps"/> lets this agent use, in order, and those it does not.</summary>
    public static (IReadOnlyList<AcpMcpServer> Offered, IReadOnlyList<AcpMcpWithheld> Withheld) ForAgent(
        IReadOnlyList<AcpMcpServer>? servers, AcpMcpCapabilities caps)
    {
        var offered = new List<AcpMcpServer>();
        var withheld = new List<AcpMcpWithheld>();
        foreach (var s in servers ?? [])
        {
            if (caps.Supports(s.Transport)) offered.Add(s);
            else withheld.Add(new AcpMcpWithheld(s.Name, TransportUnsupported));
        }
        return (offered, withheld);
    }

    /// <summary>
    /// The spec's wire shape: stdio <c>{name, command, args, env:[{name,value}]}</c> (no <c>type</c>: the default),
    /// http/sse <c>{type, name, url, headers:[{name,value}]}</c>.
    /// </summary>
    public static object Wire(AcpMcpServer s) => s.Transport == AcpMcpTransport.Stdio
        ? new
        {
            name = s.Name,
            command = s.Command ?? "",
            args = s.Args.ToArray(),
            env = s.Env.Select(e => new { name = e.Name, value = e.Value }).ToArray(),
        }
        : new
        {
            type = TransportName(s.Transport),
            name = s.Name,
            url = s.Url ?? "",
            headers = s.Headers.Select(h => new { name = h.Name, value = h.Value }).ToArray(),
        };

    public static object[] Wire(IReadOnlyList<AcpMcpServer> servers) => servers.Select(Wire).ToArray();

    /// <summary>For a log line: names and transports, never a command line, env or header value.</summary>
    public static string Describe(IReadOnlyList<AcpMcpServer> servers) =>
        servers.Count == 0 ? "none" : string.Join(", ", servers.Select(s => s.ToString()));
}
