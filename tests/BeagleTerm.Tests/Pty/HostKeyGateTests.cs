using System.Net;
using System.Net.Sockets;
using BeagleTerm.Pty.Transport;
using Microsoft.Extensions.Time.Testing;
using Tmds.Ssh;
using Xunit;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// A host typed by hand has its first key shown and trusted on the person's say-so; a host a
/// ~/.ssh/config Host block names keeps trust-on-first-use; a changed key is always refused.
/// </summary>
public class HostKeyGateTests : IDisposable
{
    public HostKeyGateTests() => HostKeyApprovals.ClearForTests();

    public void Dispose()
    {
        HostKeyApprovals.ClearForTests();
        HostKeyApprovals.Clock = TimeProvider.System;
    }

    [Theory]
    [InlineData(KnownHostResult.Unknown, false, false, true)]   // a block-named host: trust on first use
    [InlineData(KnownHostResult.Unknown, true, false, false)]   // typed by hand, not yet trusted
    [InlineData(KnownHostResult.Unknown, true, true, true)]     // typed by hand, trusted by the person
    [InlineData(KnownHostResult.Changed, false, false, false)]  // a changed key, never
    [InlineData(KnownHostResult.Changed, true, true, false)]
    [InlineData(KnownHostResult.Revoked, false, true, false)]
    public void TheDecision(KnownHostResult result, bool ask, bool approved, bool accepted)
        => Assert.Equal(accepted, HostKeyGate.Allows(result, ask, approved));

    [Fact]
    public void AnApprovalCoversThatKeyOnThatHostAndPortOnly()
    {
        HostKeyApprovals.Approve("Box.lan", 22, "abc");
        Assert.True(HostKeyApprovals.IsApproved("box.lan", 22, "abc"));
        Assert.False(HostKeyApprovals.IsApproved("box.lan", 22, "other-key"));
        Assert.False(HostKeyApprovals.IsApproved("box.lan", 2222, "abc"));
        Assert.False(HostKeyApprovals.IsApproved("other.lan", 22, "abc"));
    }

    [Fact]
    public void AnApprovalIsForTheNextConnect_NotForever()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        HostKeyApprovals.Clock = clock;
        HostKeyApprovals.Approve("box.lan", 22, "abc");
        clock.Advance(HostKeyApprovals.Lifetime - TimeSpan.FromSeconds(1));
        Assert.True(HostKeyApprovals.IsApproved("box.lan", 22, "abc"));
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.False(HostKeyApprovals.IsApproved("box.lan", 22, "abc"));
    }

    [Fact]
    public void ApprovalsAreBounded()
    {
        for (var i = 0; i < HostKeyApprovals.MaxEntries + 10; i++)
            HostKeyApprovals.Approve($"h{i}.lan", 22, "k");
        Assert.True(HostKeyApprovals.IsApproved($"h{HostKeyApprovals.MaxEntries + 9}.lan", 22, "k"));
        Assert.False(HostKeyApprovals.IsApproved("h0.lan", 22, "k"));
    }

    [Fact]
    public void AKeyIsShownTheWayOpenSshPrintsIt()
    {
        var fresh = new HostKeyFacts("unknown", "ssh-ed25519", "q3Zk9fA");
        Assert.Equal("ssh-ed25519 SHA256:q3Zk9fA", fresh.Display);
    }

    // ---- which hosts ask ----

    [Fact]
    public void AHostTypedByHandAsks_ABlockNamedOneDoesNot()
    {
        using var dirTmp = TestTempDir.Create("hostkey-ask");
        var dir = dirTmp.Path;
        var cfg = Path.Combine(dir, "config");
        File.WriteAllText(cfg, "Host build4\n  HostName 10.0.0.4\n  Port 2204\n");

        Assert.True(Ws("workspace://me@10.0.0.7", cfg).AskBeforeTrustingNewHostKey);
        Assert.False(Ws("workspace://build4", cfg).AskBeforeTrustingNewHostKey);
        // The address and port a block points at is that block's host, as the Host box reads it.
        Assert.False(Ws("workspace://me@10.0.0.4:2204", cfg).AskBeforeTrustingNewHostKey);
        // ...but not on another port.
        Assert.True(Ws("workspace://me@10.0.0.4", cfg).AskBeforeTrustingNewHostKey);
    }

    [Fact]
    public void AConfigBuiltByHandKeepsTrustOnFirstUse()
        => Assert.False(new WorkspaceTransportConfig { Hostname = "h" }.AskBeforeTrustingNewHostKey);

    private static WorkspaceTransportConfig Ws(string uri, string cfg)
        => Assert.IsType<WorkspaceTransportConfig>(TransportConfig.Parse(uri, cfg));

    // ---- the config path's settings ----

    [Fact]
    public void ATypedHostGetsAskMode_WhichTmdsOnlyHasWhenTheOptionIsUnset()
    {
        // Tmds.Ssh's option parser throws on "ask"; ask is what it does when nothing sets it.
        var asked = SshSettingsBuilder.Build(new WorkspaceTransportConfig
            { Hostname = "10.0.0.7", AskBeforeTrustingNewHostKey = true }, prompter: null);
        Assert.False(asked.Options!.ContainsKey(SshConfigOption.StrictHostKeyChecking));
        Assert.NotNull(asked.HostAuthentication);

        var tofu = SshSettingsBuilder.Build(new WorkspaceTransportConfig { Hostname = "box" }, prompter: null);
        Assert.Equal("accept-new", tofu.Options![SshConfigOption.StrictHostKeyChecking].FirstValue);
    }

    // ---- the doctor's reach step ----

    [Fact]
    public async Task ReachSaysTheHostAnswers()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var r = await ConnectionDoctor.CheckReachAsync("127.0.0.1", port, TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.Equal(DiagnosticStatus.Ok, r.Status);
        Assert.Contains($"answers on port {port}", r.Message);
    }

    [Fact]
    public async Task ReachSaysANameThatDoesNotExistCannotBeFound()
    {
        // .invalid is reserved (RFC 2606): it never resolves.
        var r = await ConnectionDoctor.CheckReachAsync("no-such-host.invalid", 22, TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.Equal(DiagnosticStatus.Error, r.Status);
        Assert.Contains("no-such-host.invalid", r.Message);
    }

    [Fact]
    public async Task ReachSaysNothingIsListening()
    {
        // Held but not listened on: a port that is given back can be another test's a moment later.
        using var held = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        held.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)held.LocalEndPoint!).Port;
        var r = await ConnectionDoctor.CheckReachAsync("127.0.0.1", port, TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.Equal(DiagnosticStatus.Error, r.Status);
        Assert.Contains($"port {port}", r.Message);
    }
}
