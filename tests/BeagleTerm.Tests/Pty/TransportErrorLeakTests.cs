using BeagleTerm.App;
using BeagleTerm.Pty.Transport;
using Xunit;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// <see cref="ConnectionFailedException"/> is on <see cref="ErrorSanitizer"/>'s allowlist, which
/// means its <c>Message</c> reaches the frontend verbatim. That is only sound while EVERY
/// construction site composes the message from the reason rather than interpolating the exception
/// it wrapped — and for a while none of them did: the transports built the message as
/// <c>"Failed to start bridge process on {Host} (command: {attachCmd}): {ex.Message}"</c>, so a
/// failed <c>sm:connect</c> replied with the daemon attach command line, deploy paths and the
/// Tmds.Ssh text. The scrub was bypassed by type.
///
/// <para>
/// One test per construction shape, because the leak was per-site: fixing four of five leaves the
/// hole open. The raw text belongs in <c>Detail</c> and <c>InnerException</c>, which the log keeps.
/// </para>
/// </summary>
public class TransportErrorLeakTests
{
    private const string Secret =
        "ssh -o BatchMode=yes user@10.0.0.7 '/home/user/.local/share/beagle-term/session-server --attach' " +
        "failed: Permission denied (publickey,password)";

    private static void AssertNoLeak(ConnectionFailedException ex)
    {
        var wire = ErrorSanitizer.ForClient(ex);

        Assert.True(ErrorSanitizer.IsUserFacing(ex));
        Assert.Equal(ex.Message, wire);
        Assert.DoesNotContain("BatchMode", wire);
        Assert.DoesNotContain("10.0.0.7", wire);
        Assert.DoesNotContain("/home/user", wire);
        Assert.DoesNotContain("publickey", wire);
        Assert.DoesNotContain("--attach", wire);
        Assert.Contains("See the diagnostic log", wire);
    }

    [Fact]
    public void WorkspacePhaseWrap_KeepsTheInnerTextOutOfTheMessage()
    {
        // WorkspaceConnection.WrapWithPhaseContext — the general bootstrap wrapper.
        Assert.True(WorkspaceConnection.WrapWithPhaseContext(
            new IOException(Secret), "bootstrap:deploy", out var wrapped, host: "user@devbox"));

        var failed = Assert.IsType<ConnectionFailedException>(wrapped);
        AssertNoLeak(failed);
        Assert.Contains("bootstrap:deploy", failed.Message);
        Assert.Contains("user@devbox", failed.Message);
        // The detail and the inner exception are what the log gets.
        Assert.Contains("BatchMode", failed.ToString());
        Assert.Same(wrapped.InnerException?.Message, Secret);
    }

    [Fact]
    public void WslWrap_KeepsTheStderrTailOutOfTheMessage()
    {
        // WslConnection.WrapWithReason — the wsl.exe stderr tail is the classic leak here.
        var failed = WslConnection.WrapWithReason(new InvalidOperationException(Secret), host: "WSL:Ubuntu");

        AssertNoLeak(failed);
        Assert.Contains("WSL:Ubuntu", failed.Message);
        Assert.Contains("BatchMode", failed.ToString());
    }

    /// <summary>
    /// What a deploy that started THIS build over a newer build's database actually reported — the
    /// daemon-start report's log head, wrapped as the stage wrapper wraps it. Before, it surfaced as
    /// "the session server did not start on the host", which sends the user to Replace: the one
    /// action that cannot work. The host-side text around the versions is the same kind of leak the
    /// tests above guard, so it must stay in the detail.
    /// </summary>
    private static Exception NewerDatabaseStartFailure() => new InvalidOperationException(
        "stage bootstrap:deploy failed",
        new InvalidOperationException(
            "Session daemon failed to start on beagle@10.0.0.7: daemon starting pid=1459428 pshome=/home/user/.beagle-term/\n" +
            "Unhandled exception. BeagleTerm.Store.SessionStoreSchemaTooNewException: " +
            new BeagleTerm.Store.SessionStoreSchemaTooNewException(storedVersion: 13, supportedVersion: 11).Message));

    private static void AssertNewerData(ConnectionFailedException failed)
    {
        Assert.Equal(ConnectionFailureReason.ServerDataNewer, failed.Reason);
        var wire = ErrorSanitizer.ForClient(failed);
        Assert.Equal(failed.Message, wire);
        Assert.Contains("newer BeagleTerm", wire);
        Assert.Contains("version 13", wire);
        Assert.Contains("supports 11", wire);
        Assert.Contains("Update BeagleTerm", wire);
        Assert.DoesNotContain("/home/user", wire);
        Assert.DoesNotContain("10.0.0.7", wire);
        Assert.DoesNotContain("pid=", wire);
        // The log keeps the host's own text.
        Assert.Contains("pshome=/home/user", failed.ToString());
    }

    [Fact]
    public void WorkspacePhaseWrap_NewerDatabase_SaysUpdateNotDidNotStart()
    {
        Assert.True(WorkspaceConnection.WrapWithPhaseContext(
            NewerDatabaseStartFailure(), "bootstrap:deploy", out var wrapped, host: "user@devbox"));

        var failed = Assert.IsType<ConnectionFailedException>(wrapped);
        AssertNewerData(failed);
        Assert.StartsWith("user@devbox has session data", failed.Message);
        Assert.DoesNotContain("did not start", failed.Message);
    }

    [Fact]
    public void WslWrap_NewerDatabase_SaysUpdateNotDidNotStart()
    {
        var failed = WslConnection.WrapWithReason(NewerDatabaseStartFailure(), host: "WSL:Ubuntu");

        AssertNewerData(failed);
        Assert.StartsWith("WSL:Ubuntu has session data", failed.Message);
    }

    [Theory]
    [InlineData(BeagleTerm.Store.StoreFaultCause.Locked, "Close that program")]
    [InlineData(BeagleTerm.Store.StoreFaultCause.NotWritable, "Allow that on the host")]
    [InlineData(BeagleTerm.Store.StoreFaultCause.DiskFull, "Free some space")]
    [InlineData(BeagleTerm.Store.StoreFaultCause.Damaged, "Close that one")]
    [InlineData(BeagleTerm.Store.StoreFaultCause.Other, "log on the host")]
    public void AHostsDatabaseThatCannotBeOpened_IsSaid_WithoutTheHostsText(BeagleTerm.Store.StoreFaultCause cause, string doThis)
    {
        var there = new BeagleTerm.Store.StoreUnavailableException(cause, "/home/user/.config/desktops.db", "saved desktops");
        var start = new InvalidOperationException("stage bootstrap:deploy failed",
            new InvalidOperationException($"Session daemon failed to start on beagle@10.0.0.7: daemon start failed: {there.LogTag} {there}"));

        foreach (var failed in new[] { WslConnection.WrapWithReason(start, host: "WSL:Ubuntu"), Wrapped() })
        {
            Assert.Equal(ConnectionFailureReason.ServerDataUnavailable, failed.Reason);
            Assert.False(AwayHostPolicy.NeedsUser(failed.Reason)); // it passes: the connect is tried again
            var wire = ErrorSanitizer.ForClient(failed);
            Assert.Contains(doThis, wire);
            Assert.DoesNotContain("/home/user", wire);
            Assert.DoesNotContain("10.0.0.7", wire);
        }

        ConnectionFailedException Wrapped()
        {
            Assert.True(WorkspaceConnection.WrapWithPhaseContext(start, "bootstrap:deploy", out var wrapped, host: "user@devbox"));
            return Assert.IsType<ConnectionFailedException>(wrapped);
        }
    }

    [Fact]
    public void ServerDataNewer_OtherStartFailures_AreNotMistakenForIt()
    {
        Assert.Null(ConnectionFailedException.ServerDataNewer(
            new InvalidOperationException("Session daemon failed to start on h: Socket did not appear within 10s")));
        Assert.Null(ConnectionFailedException.ServerDataNewer(new IOException(Secret)));
    }

    [Theory]
    [InlineData((int)ConnectionFailureReason.Timeout)]
    [InlineData((int)ConnectionFailureReason.AuthFailed)]
    [InlineData((int)ConnectionFailureReason.UploadFailed)]
    [InlineData((int)ConnectionFailureReason.BridgeFailed)]
    [InlineData((int)ConnectionFailureReason.DeployFailed)]
    public void DirectConstruction_WithDetailOnly_NeverPutsDetailInTheMessage(int reason)
    {
        // The stage-timeout, upload-stall and bridge-verify sites all build the exception this
        // way: detail only, no inner. Detail is log-only by contract.
        var failed = new ConnectionFailedException(
            (ConnectionFailureReason)reason, detail: Secret, stage: "bridge:verify", host: "user@devbox");

        AssertNoLeak(failed);
        Assert.Equal(Secret, failed.Detail);
    }

    [Fact]
    public void UserMessage_WithNoStageOrHost_IsStillAFixedPhrase()
    {
        var text = ConnectionFailedException.UserMessage(ConnectionFailureReason.HostUnreachable);

        Assert.Contains("could not be reached", text);
        Assert.DoesNotContain("{", text);
    }

    // --- Connection-state events -------------------------------------------------------

    /// <summary>
    /// The state events are the second, quieter path to the frontend: <c>EventBridge</c> forwards
    /// <c>ConnectionStateChangedEventArgs.Error</c> straight out as <c>connection:stateChanged</c>.
    /// The leak invariant in the handler gate cannot see it (the field is not spelled
    /// <c>.Message</c>), so the producers are pinned here instead — the error text on a state
    /// event must be composed or scrubbed, never a raw <c>ex.Message</c>.
    /// </summary>
    [Fact]
    public void ConnectionStateProducers_NeverForwardARawExceptionMessage()
    {
        var repoRoot = FindRepoRoot();
        string[] files =
        [
            Path.Combine(repoRoot, "src", "BeagleTerm", "Pty", "Transport", "WorkspaceConnectionManager.cs"),
            Path.Combine(repoRoot, "src", "BeagleTerm", "Pty", "Transport", "WslConnectionManager.cs"),
            Path.Combine(repoRoot, "src", "BeagleTerm", "Pty", "Transport", "RemoteConnectionManagerBase.cs"),
        ];

        var offenders = new List<string>();
        foreach (var file in files)
        {
            if (!File.Exists(file)) continue;
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                var line = StripComment(lines[i]);
                if (!line.Contains("error:", StringComparison.Ordinal)) continue;
                // The whole argument may wrap; look at this line and the next.
                var window = line + (i + 1 < lines.Length ? StripComment(lines[i + 1]) : string.Empty);
                var errorArg = window[(window.IndexOf("error:", StringComparison.Ordinal) + 6)..];
                if (errorArg.Contains(".Message", StringComparison.Ordinal)
                    && !errorArg.Contains("ErrorSanitizer", StringComparison.Ordinal)
                    && !errorArg.Contains("timeoutEx.Message", StringComparison.Ordinal))
                {
                    offenders.Add($"{Path.GetFileName(file)}:{i + 1}: {lines[i].Trim()}");
                }
            }
        }

        Assert.True(offenders.Count == 0,
            "connection-state events must not carry a raw exception message — route it through " +
            "ErrorSanitizer.ForClient:\n" + string.Join("\n", offenders));
    }

    private static string StripComment(string line)
    {
        var idx = line.IndexOf("//", StringComparison.Ordinal);
        return idx < 0 ? line : line[..idx];
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BeagleTerm.sln")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }
}
