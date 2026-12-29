using BeagleTerm.Utilities;

namespace BeagleTerm.Pty.Transport;

/// <summary>
/// A host reached with Mosh: <c>mosh://[user@]host[:ssh port]</c>. BeagleTerm signs in over SSH, exactly as for
/// <c>workspace://</c>, starts the host's own <c>mosh-server</c>, and this computer's session server speaks Mosh to it over UDP
/// (docs/features/mosh.md). Nothing of BeagleTerm's is on the host, so it has terminals there and nothing else.
/// </summary>
public sealed record MoshTransportConfig : SshEndpointConfig
{
    public const string Scheme = "mosh";

    public override string Kind => Scheme;

    /// <summary>Its own, beside the SSH connection's: the two are different connections to one host.</summary>
    public override string? ConnectionKey => $"{Scheme}:{Username ?? Environment.UserName}@{HostAlias ?? Hostname}:{Port}";
    public override string? Uri => SshStyleUri(Scheme, Username, HostAlias ?? Hostname, PortIsDefaulted ? null : Port);
    public override string HostLabel => HostAlias ?? Hostname;
    public override string? DialedHost => Hostname;
    protected override string? NameItWasReachedBy => ComputerName.IsAddress(HostLabel) ? null : HostLabel;

    /// <summary>The same host and sign-in as an SSH connection: what is offered where Mosh can't be had.</summary>
    public string SshUri => SshStyleUri("workspace", Username, HostAlias ?? Hostname, PortIsDefaulted ? null : Port);

    public override bool ServedByLocalDaemon => true;
    public override bool RunsOnThisComputer => false;

    public override string? HostWorkRefusal =>
        $"BeagleTerm has only terminals on {HostLabel} over Mosh. For files, repositories and agents there, connect over SSH.";
}
