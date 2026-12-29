using System.Net;
using System.Text.RegularExpressions;

namespace BeagleTerm.Pty.Transport;

/// <summary>
/// What one line typed into the "Connect to a host" box means: the URI it connects through, the
/// address and user it reaches, and whether it goes through a <c>~/.ssh/config</c> Host block.
/// </summary>
public sealed record HostInputResolution
{
    /// <summary>Why the text cannot be connected to, in words for the person typing; null when it can.</summary>
    public string? Error { get; init; }

    /// <summary><c>workspace</c>, <c>mosh</c>, <c>wsl</c> or <c>psremote</c>; null with an <see cref="Error"/>.</summary>
    public string? Kind { get; init; }

    /// <summary>The URI the connect is made with.</summary>
    public string? Uri { get; init; }

    /// <summary>The address it reaches (a Host block's HostName when it goes through one).</summary>
    public string? Host { get; init; }

    public string? User { get; init; }

    /// <summary>True when nobody named the user: neither the text nor a Host block (the local user is used, as ssh does).</summary>
    public bool UserIsDefault { get; init; }

    public int Port { get; init; }

    public bool PortIsDefault { get; init; }

    /// <summary>The <c>~/.ssh/config</c> Host alias the connect goes through, or null.</summary>
    public string? Alias { get; init; }

    /// <summary>
    /// How the alias was found: <c>alias</c> (the text named it), <c>hostname</c> (the text named
    /// the address a Host block points at), <c>none</c> (a literal host) or <c>uri</c> (a WSL or
    /// remoting URI, passed through).
    /// </summary>
    public string Match { get; init; } = "none";

    /// <summary>The name a saved profile would get: the alias, else the host.</summary>
    public string? SuggestedName { get; init; }
}

/// <summary>
/// Reads what a person typed to reach a host — <c>build4</c>, <c>10.0.0.7</c>,
/// <c>beagle@10.0.0.7</c>, <c>host:2222</c>, <c>ssh -p 2222 me@host</c>, or a full
/// <c>ssh://</c>/<c>workspace://</c> URI — and resolves it the way the connect will.
/// <para>
/// This is the ONE reading of that text: the picker shows the answer as the person types and
/// connects with the <see cref="HostInputResolution.Uri"/> it returns, so what is shown is what
/// is connected to. A name that matches a Host block, by alias or by its HostName, goes through
/// that block (its user, port, keys and ProxyJump apply); anything else is a literal host with the
/// local user, which is what <c>ssh host</c> does.
/// </para>
/// </summary>
public static partial class HostInputResolver
{
    private const string Usage = "Type a host name, an address, user@host or host:port";

    [GeneratedRegex(@"^[A-Za-z0-9_][A-Za-z0-9._-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex HostNamePattern();

    [GeneratedRegex(@"^[A-Za-z0-9_.][A-Za-z0-9._-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex UserPattern();

    public static HostInputResolution Resolve(
        string? input,
        IReadOnlyList<(string Alias, SshHostConfig Config)> sshHosts,
        string localUser)
    {
        var text = (input ?? "").Trim();
        if (text.Length == 0) return new HostInputResolution { Error = Usage };

        // Pass-through schemes: the connect path owns their reading.
        foreach (var scheme in new[] { "wsl", PsRemoteTransportConfig.Scheme })
        {
            if (text.StartsWith(scheme + "://", StringComparison.OrdinalIgnoreCase))
            {
                var rest = text[(scheme.Length + 3)..].Trim('/');
                return new HostInputResolution
                {
                    Kind = scheme == "wsl" ? "wsl" : scheme,
                    Uri = text,
                    Host = rest.Length == 0 ? null : rest,
                    Match = "uri",
                    SuggestedName = rest.Length == 0 ? scheme : rest
                };
            }
        }

        // Mosh signs in over SSH, so its address is read as SSH's is.
        const string mosh = MoshTransportConfig.Scheme + "://";
        if (text.StartsWith(mosh, StringComparison.OrdinalIgnoreCase))
        {
            var ssh = Resolve("workspace://" + text[mosh.Length..], sshHosts, localUser);
            return ssh.Uri is null ? ssh : ssh with { Kind = MoshTransportConfig.Scheme, Uri = mosh + ssh.Uri["workspace://".Length..] };
        }

        string target;
        int? flagPort = null;
        if (text.StartsWith("ssh://", StringComparison.OrdinalIgnoreCase))
            target = text[6..].TrimEnd('/');
        else if (text.StartsWith("workspace://", StringComparison.OrdinalIgnoreCase))
            target = text[12..].TrimEnd('/');
        else if (text.Contains("://", StringComparison.Ordinal))
            return new HostInputResolution { Error = "Only ssh://, workspace://, mosh://, wsl:// and psremote:// addresses can be opened here" };
        else if (!TryReadSshCommand(text, out target, out flagPort, out var commandError))
            return new HostInputResolution { Error = commandError };

        if (!TrySplit(target, out var user, out var host, out var port, out var splitError))
            return new HostInputResolution { Error = splitError };
        if (flagPort is not null)
        {
            if (port is not null && port != flagPort)
                return new HostInputResolution { Error = "The port is given twice, with different values" };
            port = flagPort;
        }

        var (alias, config, match) = FindHostBlock(host, port, sshHosts);

        if (alias is not null && config is not null)
        {
            var blockUser = user ?? config.User;
            var resolvedPort = port ?? config.Port ?? 22;
            return new HostInputResolution
            {
                Kind = "workspace",
                Uri = BuildUri(user, alias, port),
                Host = config.HostName ?? alias,
                User = blockUser ?? localUser,
                UserIsDefault = blockUser is null,
                Port = resolvedPort,
                PortIsDefault = port is null && config.Port is null,
                Alias = alias,
                Match = match,
                SuggestedName = alias
            };
        }

        var literalUser = user ?? localUser;
        return new HostInputResolution
        {
            Kind = "workspace",
            // The user is always written into a literal host's URI: the box showed it, so the
            // connect uses exactly it rather than whatever a later default would be.
            Uri = BuildUri(literalUser, host, port),
            Host = host,
            User = literalUser,
            UserIsDefault = user is null,
            Port = port ?? 22,
            PortIsDefault = port is null,
            Match = "none",
            SuggestedName = host
        };
    }

    /// <summary>
    /// Accepts a pasted <c>ssh [-p port] [-l user] target</c> as well as a bare target. Any other
    /// option is refused by name rather than half-read.
    /// </summary>
    private static bool TryReadSshCommand(string text, out string target, out int? port, out string? error)
    {
        target = text;
        port = null;
        error = null;
        var words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 1) return true;
        if (!string.Equals(words[0], "ssh", StringComparison.Ordinal))
        {
            error = "A host name has no spaces. " + Usage;
            return false;
        }

        string? loginUser = null;
        string? found = null;
        for (var i = 1; i < words.Length; i++)
        {
            var w = words[i];
            if (w is "-p" or "-l")
            {
                if (i + 1 >= words.Length) { error = $"'{w}' needs a value"; return false; }
                var value = words[++i];
                if (w == "-p")
                {
                    if (!TryParsePort(value, out var p)) { error = "The port must be a number from 1 to 65535"; return false; }
                    port = p;
                }
                else loginUser = value;
            }
            else if (w.StartsWith('-'))
            {
                error = $"The ssh option '{w}' is not read here; put it in ~/.ssh/config, or type just the host";
                return false;
            }
            else if (found is null) found = w;
            else { error = "Only a host can follow ssh here, not a command to run"; return false; }
        }

        if (found is null) { error = Usage; return false; }
        target = loginUser is not null && !found.Contains('@') ? $"{loginUser}@{found}" : found;
        return true;
    }

    private static bool TrySplit(string target, out string? user, out string host, out int? port, out string? error)
    {
        user = null;
        host = "";
        port = null;
        error = null;

        var at = target.LastIndexOf('@');
        if (at >= 0)
        {
            user = Uri.UnescapeDataString(target[..at]);
            target = target[(at + 1)..];
            if (user.Length == 0) { error = "The user name before @ is empty"; return false; }
            if (!UserPattern().IsMatch(user)) { error = "The user name can use letters, digits, '.', '_' and '-'"; return false; }
        }

        if (target.StartsWith('['))
        {
            var close = target.IndexOf(']');
            if (close < 0) { error = "An IPv6 address in [brackets] is missing its ']'"; return false; }
            host = target[1..close];
            var after = target[(close + 1)..];
            if (after.StartsWith(':'))
            {
                if (!TryParsePort(after[1..], out var p)) { error = "The port must be a number from 1 to 65535"; return false; }
                port = p;
            }
            else if (after.Length > 0) { error = "Nothing can follow an IPv6 address but :port"; return false; }
            if (!IPAddress.TryParse(host, out _)) { error = $"'{host}' is not an IPv6 address"; return false; }
            return true;
        }

        // A bare IPv6 address has several colons and no port.
        if (target.Count(c => c == ':') > 1)
        {
            if (!IPAddress.TryParse(target, out _)) { error = $"'{target}' is not an address. Write an IPv6 address with a port as [address]:port"; return false; }
            host = target;
            return true;
        }

        var colon = target.IndexOf(':');
        if (colon >= 0)
        {
            if (!TryParsePort(target[(colon + 1)..], out var p)) { error = "The port must be a number from 1 to 65535"; return false; }
            port = p;
            target = target[..colon];
        }

        if (target.Length == 0) { error = Usage; return false; }
        if (!HostNamePattern().IsMatch(target))
        {
            error = "A host name can use letters, digits, '.', '_' and '-'";
            return false;
        }
        host = target;
        return true;
    }

    /// <summary>
    /// The Host block the text names: by alias first (what <c>ssh build4</c> reads), then by the
    /// HostName a block points at, so typing a box's address finds the block written for it. A
    /// port the text gives must agree with the block's for the address match to count.
    /// </summary>
    private static (string? Alias, SshHostConfig? Config, string Match) FindHostBlock(
        string host, int? port, IReadOnlyList<(string Alias, SshHostConfig Config)> sshHosts)
    {
        foreach (var (alias, config) in sshHosts)
        {
            if (string.Equals(alias, host, StringComparison.OrdinalIgnoreCase))
                return (alias, config, "alias");
        }
        // `ssh 10.0.0.4` reaches port 22 whatever a block says, so an address matches a block only
        // on the port it will actually use, and only when exactly one block fits: several aliases
        // for one address and port could each mean different keys or users, and guessing among
        // them would connect as someone the person did not pick.
        var wanted = port ?? 22;
        var hits = sshHosts
            .Where(h => h.Config.HostName is { } hn
                        && string.Equals(hn, host, StringComparison.OrdinalIgnoreCase)
                        && (h.Config.Port ?? 22) == wanted)
            .Take(2)
            .ToList();
        return hits.Count == 1 ? (hits[0].Alias, hits[0].Config, "hostname") : (null, null, "none");
    }

    /// <summary>
    /// The alias of the Host block that names <paramref name="host"/> (by alias, or by its address
    /// and port), or null when none does: a host typed by hand. The connect asks this to decide
    /// whether a first-seen host key may be trusted on sight (<c>WorkspaceTransportConfig.AskBeforeTrustingNewHostKey</c>),
    /// so the Host box and the connect agree on what "in ~/.ssh/config" means.
    /// </summary>
    public static string? BlockNaming(string host, int? port, IReadOnlyList<(string Alias, SshHostConfig Config)> sshHosts)
        => FindHostBlock(host, port, sshHosts).Alias;

    private static string BuildUri(string? user, string host, int? port)
    {
        var h = host.Contains(':') ? $"[{host}]" : host;
        var u = user is null ? "" : Uri.EscapeDataString(user) + "@";
        var p = port is null ? "" : ":" + port.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return $"workspace://{u}{h}{p}";
    }

    private static bool TryParsePort(string text, out int port)
        => int.TryParse(text, System.Globalization.NumberStyles.None,
               System.Globalization.CultureInfo.InvariantCulture, out port)
           && port is >= 1 and <= 65535;
}
