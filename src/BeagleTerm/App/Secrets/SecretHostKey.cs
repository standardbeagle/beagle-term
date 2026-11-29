using System.Text.RegularExpressions;
using BeagleTerm.Pty.Transport;

namespace BeagleTerm.App.Secrets;

/// <summary>
/// A host as the user typed it into a secret's scope → the connection key a <c>host:</c> scope must
/// name. A key that matches no connection lends to nothing and says nothing, so the answer has to
/// be the key the connect itself will use — which only the backend knows.
/// </summary>
/// <remarks>
/// The frontend used to derive this by hand (<c>normalizeHostKey</c>): <c>user@host:22</c> with the
/// port defaulted to 22 and the user required. It could not see what the connect reads from
/// <c>~/.ssh/config</c> — an alias's <c>HostName</c>, <c>Port</c> and <c>User</c> — nor the account
/// name a user-less connect fills in, so a scope it produced for an alias or a non-22 host named a
/// key no connection was ever reported under. This parses the input through the same
/// <see cref="TransportConfig.Parse(string?, string?)"/> the connect uses and answers its
/// <see cref="TransportConfig.ConnectionKey"/>.
/// </remarks>
internal static partial class SecretHostKey
{
    public readonly record struct Answer(string? ConnectionKey, string? Note, string? Error);

    private const string Usage = "Write user@host[:port] for SSH, an SSH host alias, or a WSL distro name.";

    public static Answer Resolve(string? input, string? sshConfigPath = null)
    {
        var text = input?.Trim() ?? "";
        if (text.Length == 0) return new(null, null, "Enter a host.");

        var wsl = WslPrefix().Match(text);
        if (wsl.Success)
        {
            var distro = wsl.Groups[1].Value;
            if (distro.Length > 0 && !Word().IsMatch(distro))
                return new(null, null, "A WSL distro name has no spaces or slashes.");
            return new(new WslTransportConfig { Distro = distro.Length == 0 ? null : distro }.ConnectionKey, null, null);
        }

        // ssh:// and workspace:// name the same host: a secret is lent through the session server,
        // so the key is the workspace connection's.
        var host = SshPrefix().Replace(text, "");
        if (host.Contains('@') || host.Contains(':'))
        {
            if (!SshHost().IsMatch(host)) return new(null, null, Usage);
            return Workspace(host, sshConfigPath, note: null);
        }

        if (!Word().IsMatch(host)) return new(null, null, Usage);
        // A bare name is an SSH alias when the config defines one, else a WSL distro — said either way.
        if (SshConfigReader.Resolve(host, sshConfigPath) is not null)
            return Workspace(host, sshConfigPath, $"Read as the SSH host alias “{host}”.");
        return new(new WslTransportConfig { Distro = host }.ConnectionKey,
            $"Read as the WSL distro “{host}”. For an SSH host, write user@{host}.", null);
    }

    private static Answer Workspace(string host, string? sshConfigPath, string? note)
    {
        try
        {
            return TransportConfig.Parse($"workspace://{host}", sshConfigPath)?.ConnectionKey is { } key
                ? new(key, note, null)
                : new(null, null, Usage);
        }
        catch (ArgumentException)
        {
            return new(null, null, "The port must be from 1 to 65535.");
        }
    }

    [GeneratedRegex(@"^wsl:(?://)?(.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex WslPrefix();

    [GeneratedRegex(@"^(?:ssh|workspace)://", RegexOptions.IgnoreCase)]
    private static partial Regex SshPrefix();

    [GeneratedRegex(@"^[\w.-]+$")]
    private static partial Regex Word();

    /// <summary><c>[user@]host[:port]</c> with a non-empty user and host, and nothing else.</summary>
    [GeneratedRegex(@"^(?:[^@\s/:]+@)?[^@\s/:]+(?::\d{1,5})?$")]
    private static partial Regex SshHost();
}
