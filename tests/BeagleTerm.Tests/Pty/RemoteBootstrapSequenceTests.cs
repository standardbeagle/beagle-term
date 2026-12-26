using BeagleTerm.Pty.Transport;
using BeagleTerm.Utilities;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// The one remote bootstrap (<see cref="RemoteConnectionBase.RunBootstrapSequenceAsync"/>), driven
/// through a scripted host. Each transport used to carry its own copy of this sequence, and
/// neither copy was reachable by a test — only its pieces were (the confirmation, the lock
/// scripts, Evaluate). These pin the sequence the pieces are assembled into.
/// </summary>
public sealed class RemoteBootstrapSequenceTests
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;
    private const string Rid = "linux-x64";
    private const string Local = "aaaa1111";

    private static RemoteConnectionBase.BootstrapProbe Probe(
        string? remoteHash = Local, bool socket = true, bool binary = true) =>
        new(Rid, "10.0.100", remoteHash, null, socket, binary, socket);

    private static readonly BeagleTerm.Utilities.EarlyBuildMark Early = new("early", DateTimeOffset.UnixEpoch.AddDays(1));

    /// <summary>A host whose probe answers come from a queue and whose scripts are recorded.</summary>
    private sealed class ScriptedHost : RemoteConnectionBase
    {
        public readonly Queue<BootstrapProbe> Probes = new();
        public BootstrapProbe LastProbe;
        public readonly Queue<string> LockAnswers = new();
        public readonly List<string> LockScripts = new();
        public readonly List<string> Cleanups = new();
        /// <summary>What the host says it has (<see cref="HostPreflight"/>); empty is "could not be asked".</summary>
        public string HostReport = "";
        public readonly List<string> Preflights = new();
        public readonly List<DeployStep> Deploys = new();
        public bool? Flavor;
        public string? EmbeddedDir = "/embedded";
        public Exception? DeployFailure;
        public bool HostUp = true;
        /// <summary>Whether this transport asks before a first install (SSH does).</summary>
        public bool Asks;
        private protected override bool AsksBeforeFirstInstall => Asks;
        private protected override long? InstallSizeMb(SelectedServer server) => 71;
        public int ProbeCount;

        public Task RunAsync() => RunBootstrapSequenceAsync(null, CancellationToken.None);

        private BootstrapProbe Next()
        {
            ProbeCount++;
            if (Probes.Count > 0) LastProbe = Probes.Dequeue();
            return LastProbe;
        }

        private protected override Task<BootstrapProbe> ProbeForBootstrapAsync(
            IProgress<ConnectionProgress>? progress, CancellationToken ct) => Task.FromResult(Next());

        private protected override Task<BootstrapProbe> ReprobeForBootstrapAsync(CancellationToken ct)
            => Task.FromResult(Next());

        private protected override Task<bool> HostMayBeServingAsync(CancellationToken ct) => Task.FromResult(HostUp);

        private protected override SelectedServer SelectServer(string rid, string dotnetVersion)
            => new(rid, EmbeddedDir, UseFd: false, LocalHash: EmbeddedDir is null ? null : Local);

        private protected override void UseServerFlavor(bool frameworkDependent) => Flavor = frameworkDependent;

        private protected override Exception ServerNotFound(string rid) => new FileNotFoundException("no server for " + rid);

        private protected override Task<string?> RunHostScriptAsync(string script, CancellationToken ct)
        {
            if (script.Contains(HostPreflight.DoneLine, StringComparison.Ordinal))
            {
                Preflights.Add(script);
                return Task.FromResult<string?>(HostReport);
            }
            LockScripts.Add(script);
            return Task.FromResult<string?>(LockAnswers.Count > 0 ? LockAnswers.Dequeue() : DeployLockHeldMarker);
        }

        private protected override Task RunHostCleanupAsync(string script, CancellationToken ct)
        {
            lock (Cleanups) Cleanups.Add(script);
            return Task.CompletedTask;
        }

        private protected override Task DeployAndStartAsync(DeployStep step, CancellationToken ct)
        {
            Deploys.Add(step);
            return DeployFailure is null ? Task.CompletedTask : Task.FromException(DeployFailure);
        }

        public bool Released(DeployLockOwner owner)
        {
            lock (Cleanups) return Cleanups.Contains(RemoveDeployLockScript(owner.Token));
        }

        public override string Host => "scripted";
        public override void Dispose() { }
        protected override bool IsConnected => false;
        protected override string NotConnectedMessage => "not connected";
        protected override int BridgeVerifyTimeoutMs => 1000;
        protected override void LogBridge(string message) { }
        protected override string WatchdogDeadReason => "watchdog";
        protected override string BridgeExitedImmediatelyMessage => "exited";
        protected override Exception BridgeVerifyFailure(string message) => new IOException(message);
        protected override bool OnDisconnecting(TransportDisconnectedEventArgs e) => false;
        protected override Task<bool?> ProbeSocketAliveAsync(CancellationToken ct) => Task.FromResult<bool?>(null);
    }

    [Fact]
    public async Task AHostAlreadyServingThisBuild_IsProbedOnce_AndNothingElse()
    {
        var host = new ScriptedHost();
        host.Probes.Enqueue(Probe());

        await host.RunAsync().WaitAsync(Bound);

        Assert.Empty(host.LockScripts);
        Assert.Empty(host.Deploys);
        Assert.False(host.Flavor); // the flavor is still recorded: the attach invokes it
    }

    [Fact]
    public async Task AStoppedHost_IsDeployedUnderTheLock_AndTheLockIsReleased()
    {
        var host = new ScriptedHost();
        host.Probes.Enqueue(Probe(remoteHash: null, socket: false, binary: false));

        await host.RunAsync().WaitAsync(Bound);

        var step = Assert.Single(host.Deploys);
        Assert.True(step.Decision.NeedsDeploy);
        Assert.True(step.Decision.NeedsDaemonStart);
        Assert.Equal(Local, step.Server.LocalHash);
        Assert.True(host.Released(step.Lock), "the lock taken for the deploy was not released");
    }

    /// <summary>Asked before anything is sent: a host that cannot run the server gets no payload, and a typed answer.</summary>
    [Fact]
    public async Task AHostThatCannotRunTheServer_IsToldWhatItNeeds_BeforeAnythingIsSent()
    {
        var host = new ScriptedHost { HostReport = HostPreflightTests.Report(noLibs: "libssl") };
        host.Probes.Enqueue(Probe(remoteHash: null, socket: false, binary: false));

        var ex = await Assert.ThrowsAsync<ConnectionFailedException>(() => host.RunAsync().WaitAsync(Bound));

        Assert.Equal(ConnectionFailureReason.HostSetupNeeded, ex.Reason);
        Assert.Contains("sudo apt-get install -y openssl", ex.Message);
        Assert.Empty(host.Deploys);
        Assert.Contains(host.Cleanups, s => s.Contains("rm -rf \"$_LOCK\"", StringComparison.Ordinal));
    }

    /// <summary>Nobody agreed to put the server on this host: the connect ends before the lock, the first thing it would write.</summary>
    [Fact]
    public async Task AFirstInstallNobodyAgreedTo_WritesNothing_AndSaysWhatItWouldSend()
    {
        var host = new ScriptedHost { Asks = true, MayInstall = () => false, HostReport = HostPreflightTests.Report() };
        host.Probes.Enqueue(Probe(remoteHash: null, socket: false, binary: false));

        var ex = await Assert.ThrowsAsync<ConnectionFailedException>(() => host.RunAsync().WaitAsync(Bound));

        Assert.Equal(HostSetupKind.FirstInstall, ex.Setup!.Kind);
        Assert.Equal(71, ex.Setup.SizeMb);
        Assert.Empty(host.LockScripts);
        Assert.Empty(host.Cleanups);
        Assert.Empty(host.Deploys);
        Assert.DoesNotContain("chmod +x", Assert.Single(host.Preflights)); // the check that writes nothing
    }

    [Fact]
    public async Task AFirstInstallOnAHostThatCannotRunTheServer_SaysThatInsteadOfAsking()
    {
        var host = new ScriptedHost { Asks = true, MayInstall = () => false, HostReport = HostPreflightTests.Report(noLibs: "libssl") };
        host.Probes.Enqueue(Probe(remoteHash: null, socket: false, binary: false));

        var ex = await Assert.ThrowsAsync<ConnectionFailedException>(() => host.RunAsync().WaitAsync(Bound));

        Assert.Equal(HostSetupKind.MissingLibrary, ex.Setup!.Kind);
        Assert.Empty(host.LockScripts);
    }

    /// <summary>The question is about a host that has nothing: an agreed install, an installed server and an upgrade go on as before.</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task AnAgreedInstall_OrAHostThatHasTheServer_IsNotAsked(bool agreed, bool installed)
    {
        var host = new ScriptedHost { Asks = true, MayInstall = () => agreed };
        host.Probes.Enqueue(Probe(remoteHash: installed ? "older" : null, socket: false, binary: installed));

        await host.RunAsync().WaitAsync(Bound);

        Assert.True(Assert.Single(host.Deploys).Decision.NeedsDeploy);
    }

    /// <summary>An install from before a library was removed: the start fails, and the host is asked why.</summary>
    [Fact]
    public async Task AStartThatFails_OnAHostThatLostSomething_SaysWhat()
    {
        var host = new ScriptedHost
        {
            DeployFailure = new InvalidOperationException("Session daemon failed to start"),
            HostReport = HostPreflightTests.Report(noLibs: "libssl"),
        };
        host.Probes.Enqueue(Probe(socket: false)); // this build is installed: nothing to deploy, only to start

        var ex = await Assert.ThrowsAsync<ConnectionFailedException>(() => host.RunAsync().WaitAsync(Bound));

        Assert.Equal("libssl is not installed", ex.Setup!.Reason);
        Assert.Contains("failed to start", ex.Detail);
    }

    /// <summary>The phone's watch asks with a script that writes nothing, and gets the same typed answer.</summary>
    [Fact]
    public async Task AnAttachOnlyConnect_TellsSetupNeededFromNotRunning_WithoutWritingOnTheHost()
    {
        foreach (var (report, reason) in new[]
        {
            (HostPreflightTests.Report(noTools: "tar"), ConnectionFailureReason.HostSetupNeeded),
            (HostPreflightTests.Report(), ConnectionFailureReason.DaemonNotRunning),
        })
        {
            var host = new ScriptedHost { HostReport = report, ConnectPolicy = RemoteConnectPolicy.AttachOnly };
            host.Probes.Enqueue(Probe(remoteHash: null, socket: false, binary: false));

            var ex = await Assert.ThrowsAsync<ConnectionFailedException>(() => host.RunAsync().WaitAsync(Bound));

            Assert.Equal(reason, ex.Reason);
            Assert.Equal(RemoteConnectionBase.AttachProbeStage, ex.Stage);
            Assert.DoesNotContain("chmod +x", Assert.Single(host.Preflights));
            Assert.Empty(host.LockScripts);
        }
    }

    [Fact]
    public async Task AFailedDeploy_StillReleasesTheLock()
    {
        var host = new ScriptedHost { DeployFailure = new IOException("extract failed") };
        host.Probes.Enqueue(Probe(remoteHash: null, socket: false));

        await Assert.ThrowsAsync<IOException>(() => host.RunAsync().WaitAsync(Bound));

        Assert.True(host.Released(Assert.Single(host.Deploys).Lock));
    }

    [Fact]
    public async Task AnotherDeployerThatFinishedMeanwhile_IsAttachedTo_NotDeployedOver()
    {
        // The probe before the lock saw nothing serving; the re-probe under it finds the build
        // another window just installed and started. Deploying anyway killed that daemon.
        var host = new ScriptedHost();
        host.Probes.Enqueue(Probe(remoteHash: null, socket: false));
        host.Probes.Enqueue(Probe());

        await host.RunAsync().WaitAsync(Bound);

        Assert.Single(host.LockScripts);
        Assert.Empty(host.Deploys);
        Assert.Contains(host.Cleanups, s => s.Contains("rm -rf \"$_LOCK\"", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALockHeldElsewhere_AttachesToAServingDaemon_AndOtherwiseFails(bool servingAfterTheWait)
    {
        var host = new ScriptedHost();
        host.Probes.Enqueue(Probe(remoteHash: null, socket: false));
        host.LockAnswers.Enqueue(DeployLockBusyMarkerOutput);
        host.LockAnswers.Enqueue(DeployLockBusyMarkerOutput);
        host.Probes.Enqueue(servingAfterTheWait ? Probe() : Probe(remoteHash: null, socket: false));

        var run = host.RunAsync().WaitAsync(Bound);
        if (servingAfterTheWait)
        {
            await run;
        }
        else
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => run);
            Assert.Contains("Another deploy is in progress on scripted", ex.Message);
        }

        Assert.Equal(2, host.LockScripts.Count); // one look, one bounded wait
        Assert.Empty(host.Deploys);
    }

    /// <summary>The upgrade was approved, but another window has the lock: the connect attaches to whatever serves, and says so when that is still older.</summary>
    [Theory]
    [InlineData("theirs", true)]
    [InlineData(Local, false)]
    public async Task ALockHeldElsewhereDuringAnUpgrade_ReportsTheServerThatStayedOlder(string servingAfterTheWait, bool older)
    {
        var host = new ScriptedHost { ReplacementConfirmer = new RecordingConfirmer() };
        host.Probes.Enqueue(Probe(remoteHash: "theirs"));
        host.Probes.Enqueue(Probe(remoteHash: "theirs")); // looked at again after the approval
        host.Probes.Enqueue(Probe(remoteHash: servingAfterTheWait));
        host.LockAnswers.Enqueue(DeployLockBusyMarkerOutput);
        host.LockAnswers.Enqueue(DeployLockBusyMarkerOutput);

        await host.RunAsync().WaitAsync(Bound);

        Assert.Equal(3, host.ProbeCount);
        Assert.Empty(host.Deploys);
        Assert.Equal(older ? "theirs" : null, host.OlderServer?.RemoteVersion);
        Assert.Equal(older, host.OlderServer?.UpgradeFailure is not null);
    }

    /// <summary>Approves every question and records which replacements it was told were performed.</summary>
    private sealed class RecordingConfirmer : IServerReplacementConfirmer
    {
        public int Asked;
        public readonly List<ServerReplacementQuestion> Performed = new();

        public Task<bool> ConfirmReplaceAsync(
            string connectionKey, ServerReplacementContext context, CancellationToken ct)
        {
            Interlocked.Increment(ref Asked);
            return Task.FromResult(true);
        }

        public void ReplacementPerformed(string connectionKey, ServerReplacementQuestion question)
        {
            lock (Performed) Performed.Add(question);
        }
    }

    [Fact]
    public async Task ReplacingAServingDaemon_SpendsTheApproval()
    {
        // Another window's build is serving; the user approves; the deploy runs. The approval must
        // be reported spent, or it goes on approving that window's every takeover (the A/B storm).
        var confirmer = new RecordingConfirmer();
        var host = new ScriptedHost { ReplacementConfirmer = confirmer };
        host.Probes.Enqueue(Probe(remoteHash: "theirs"));

        await host.RunAsync().WaitAsync(Bound);

        Assert.True(Assert.Single(host.Deploys).Decision.ReplacesRunningServer);
        Assert.Equal(1, confirmer.Asked);
        Assert.Equal(ServerReplacementQuestion.VersionMismatch, Assert.Single(confirmer.Performed));
    }

    [Fact]
    public async Task AHostKeepingAnEarlyBuild_IsAttachedTo_WithNoQuestionAndNoUpgrade()
    {
        var confirmer = new RecordingConfirmer();
        var host = new ScriptedHost { ReplacementConfirmer = confirmer };
        host.Probes.Enqueue(Probe(remoteHash: "early") with { EarlyBuild = Early });

        await host.RunAsync().WaitAsync(Bound);

        Assert.Equal(1, host.ProbeCount);
        Assert.Equal(0, confirmer.Asked);
        Assert.Empty(host.LockScripts);
        Assert.Empty(host.Deploys);
        Assert.Null(host.OlderServer); // what the manager starts its automatic upgrade from
        Assert.Equal(Early, host.EarlyBuild); // what the window shows on the host's tag
    }

    [Fact]
    public async Task AnEarlyBuildInstalledWhileTheUserWasAsked_IsNotReplacedOnThatAnswer()
    {
        var host = new ScriptedHost { ReplacementConfirmer = new RecordingConfirmer() };
        host.Probes.Enqueue(Probe(remoteHash: "older"));
        host.Probes.Enqueue(Probe(remoteHash: "early") with { EarlyBuild = Early });

        await host.RunAsync().WaitAsync(Bound);

        Assert.Empty(host.Deploys);
        Assert.Equal(Early, host.EarlyBuild);
    }

    /// <summary>The window was updated to the very build the host tries out: still a marked host, and still nothing to do.</summary>
    [Fact]
    public async Task AWindowOnTheEarlyBuildItself_AttachesAndStillSaysSo()
    {
        var host = new ScriptedHost();
        var mark = Early with { Build = Local };
        host.Probes.Enqueue(Probe() with { EarlyBuild = mark });

        await host.RunAsync().WaitAsync(Bound);

        Assert.Empty(host.LockScripts);
        Assert.Equal(mark, host.EarlyBuild);
    }

    /// <summary>The early build was installed as the other flavor than this window would pick now: still that server, attached with its own flavor.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnEarlyBuildOfTheOtherFlavor_IsKeptToo(bool attachOnly)
    {
        var host = attachOnly ? AttachOnlyHost() : new ScriptedHost();
        host.Probes.Enqueue(Probe(remoteHash: "older") with { VersionFd = "early", EarlyBuild = Early });

        await host.RunAsync().WaitAsync(Bound);

        Assert.True(host.Flavor);
        Assert.Empty(host.LockScripts);
        Assert.Null(host.OlderServer);
        Assert.Equal(Early, host.EarlyBuild);
    }

    /// <summary>Installed while the user was asked, or while the deploy lock was waited for; the approval was about no known build.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task AnEarlyBuildOfTheOtherFlavor_ThatArrivesDuringTheConnect_IsNotReplaced(int probesBefore)
    {
        var host = new ScriptedHost { ReplacementConfirmer = new RecordingConfirmer() };
        for (var i = 0; i < probesBefore; i++) host.Probes.Enqueue(Probe(remoteHash: null));
        host.Probes.Enqueue(Probe(remoteHash: null) with { VersionFd = "early", EarlyBuild = Early });

        await host.RunAsync().WaitAsync(Bound);

        Assert.Empty(host.Deploys);
        Assert.True(host.Flavor);
        Assert.Equal(Early, host.EarlyBuild);
    }

    /// <summary>.NET was removed under it: attaching with that flavor cannot start, so the window's own build goes there as before.</summary>
    [Fact]
    public async Task AnEarlyBuildThatTheHostsDotnetCannotRun_IsNotKept()
    {
        var host = new ScriptedHost { ReplacementConfirmer = new RecordingConfirmer() };
        host.Probes.Enqueue(Probe(remoteHash: null) with { DotnetVersion = "MISSING", VersionFd = "early", EarlyBuild = Early });

        await host.RunAsync().WaitAsync(Bound);

        Assert.False(host.Flavor);
        Assert.Single(host.Deploys);
        Assert.Null(host.EarlyBuild);
    }

    [Fact]
    public async Task AnAttachOnlyConnect_SaysThatTheHostRunsAnEarlyBuild()
    {
        var host = AttachOnlyHost();
        host.Probes.Enqueue(Probe(remoteHash: "early") with { EarlyBuild = Early });

        await host.RunAsync().WaitAsync(Bound);

        Assert.Equal(Early, host.EarlyBuild);
    }

    [Fact]
    public async Task AnEarlyBuildThatIsDown_IsDeployedOver()
    {
        var host = new ScriptedHost();
        host.Probes.Enqueue(Probe(remoteHash: "early", socket: false) with { EarlyBuild = Early });

        await host.RunAsync().WaitAsync(Bound);

        Assert.True(Assert.Single(host.Deploys).Decision.NeedsDeploy);
        Assert.Null(host.EarlyBuild);
    }

    [Fact]
    public async Task ADeployThatReplacedNothing_OrFailed_SpendsNoApproval()
    {
        // A stopped host replaces nothing; a failed deploy replaced nothing yet. In both the
        // approval (if any) still stands, so a retry of the same connect is not re-asked.
        var stopped = new RecordingConfirmer();
        var host = new ScriptedHost { ReplacementConfirmer = stopped };
        host.Probes.Enqueue(Probe(remoteHash: null, socket: false));
        await host.RunAsync().WaitAsync(Bound);
        Assert.Single(host.Deploys);
        Assert.Empty(stopped.Performed);

        var failing = new RecordingConfirmer();
        var failed = new ScriptedHost { ReplacementConfirmer = failing, DeployFailure = new IOException("upload failed") };
        failed.Probes.Enqueue(Probe(remoteHash: "theirs"));
        await Assert.ThrowsAsync<IOException>(() => failed.RunAsync().WaitAsync(Bound));
        Assert.Equal(1, failing.Asked);
        Assert.Empty(failing.Performed);
    }

    private static string DeployLockBusyMarkerOutput => RemoteConnectionBase.DeployLockBusyMarker + "\n";

    [Fact]
    public async Task NoDaemonNoBinaryAndNothingToDeploy_IsTheTransportsServerNotFound()
    {
        var host = new ScriptedHost { EmbeddedDir = null };
        host.Probes.Enqueue(Probe(remoteHash: null, socket: false, binary: false));

        var ex = await Assert.ThrowsAsync<FileNotFoundException>(() => host.RunAsync().WaitAsync(Bound));
        Assert.Equal("no server for " + Rid, ex.Message);
    }

    // --- Attach-only (the web host's view of a remote host for paired devices) ----------------------------------

    private static ScriptedHost AttachOnlyHost() => new() { ConnectPolicy = RemoteConnectPolicy.AttachOnly };

    private static void AssertTheHostWasNotChanged(ScriptedHost host)
    {
        Assert.Empty(host.LockScripts);
        Assert.Empty(host.Deploys);
        Assert.Empty(host.Cleanups);
    }

    [Fact]
    public async Task AttachOnly_AStoppedHost_IsNotRunning_AndNothingIsDeployedLockedOrStarted()
    {
        var host = AttachOnlyHost();
        host.Probes.Enqueue(Probe(remoteHash: null, socket: false, binary: false));

        var ex = await Assert.ThrowsAsync<ConnectionFailedException>(() => host.RunAsync().WaitAsync(Bound));

        Assert.Equal(ConnectionFailureReason.DaemonNotRunning, ex.Reason);
        Assert.Equal(1, host.ProbeCount);
        AssertTheHostWasNotChanged(host);
    }

    [Fact]
    public async Task AttachOnly_AnInstalledButStoppedDaemon_IsNotStarted()
    {
        // The binary is there and current: a full connect would start it. Attach-only starts nothing.
        var host = AttachOnlyHost();
        host.Probes.Enqueue(Probe(remoteHash: Local, socket: false, binary: true));

        var ex = await Assert.ThrowsAsync<ConnectionFailedException>(() => host.RunAsync().WaitAsync(Bound));

        Assert.Equal(ConnectionFailureReason.DaemonNotRunning, ex.Reason);
        AssertTheHostWasNotChanged(host);
    }

    [Fact]
    public async Task AttachOnly_AServingDaemonOfAnotherBuild_IsAttachedTo_NeverReplaced()
    {
        // A full connect would ask to replace it and deploy this build; attach-only asks nobody and changes nothing.
        var host = AttachOnlyHost();
        host.Probes.Enqueue(Probe(remoteHash: "other-build"));

        await host.RunAsync().WaitAsync(Bound);

        Assert.Equal(1, host.ProbeCount);
        AssertTheHostWasNotChanged(host);
        Assert.NotNull(host.Flavor); // the attach still knows which payload the daemon runs
    }

    [Fact]
    public async Task AttachOnly_AHostThatIsNotUp_IsNotRunning_WithoutBeingProbed()
    {
        // A WSL distro that is stopped: probing it would boot it.
        var host = AttachOnlyHost();
        host.HostUp = false;
        host.Probes.Enqueue(Probe());

        var ex = await Assert.ThrowsAsync<ConnectionFailedException>(() => host.RunAsync().WaitAsync(Bound));

        Assert.Equal(ConnectionFailureReason.DaemonNotRunning, ex.Reason);
        Assert.Equal(0, host.ProbeCount);
        AssertTheHostWasNotChanged(host);
    }

    [Fact]
    public void AttachOnly_TheProbeScripts_ReadTheSocketButNeverRemoveIt()
    {
        foreach (var (full, attach) in new[]
        {
            (WslConnection.ProbeScriptFor(RemoteConnectPolicy.Full), WslConnection.ProbeScriptFor(RemoteConnectPolicy.AttachOnly)),
            (WorkspaceConnection.ProbeScriptFor(RemoteConnectPolicy.Full), WorkspaceConnection.ProbeScriptFor(RemoteConnectPolicy.AttachOnly)),
        })
        {
            Assert.Contains("rm -f", full);
            Assert.DoesNotContain("rm -", attach);
            // The one difference: the stale-socket cleanup becomes a read of the pid file the state report needs.
            Assert.Equal(
                full.Replace(RemoteConnectionBase.RemoteStaleSocketCleanupScript, RemoteConnectionBase.RemoteSocketPidReadScript, StringComparison.Ordinal),
                attach);
        }
        Assert.Equal(WslConnection.ProbeScript, WslConnection.ProbeScriptFor(RemoteConnectPolicy.Full));
    }
}
