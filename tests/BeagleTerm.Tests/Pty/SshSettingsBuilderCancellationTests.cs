using BeagleTerm.Pty.Transport;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Pty;

public sealed class SshSettingsBuilderCancellationTests
{
    [Theory]
    [InlineData("/home/u/.ssh/id_ed25519", "/home/u/.ssh/id_ed25519-cert.pub")]
    [InlineData("C:\\Users\\u\\.ssh\\id_rsa", "C:\\Users\\u\\.ssh\\id_rsa-cert.pub")]
    public void CertificatePathFor_UsesOpenSshNaming(string identity, string expected)
        => Assert.Equal(expected, SshSettingsBuilder.CertificatePathFor(identity));

    [Fact]
    public void CertificatePathFor_BlankIdentity_IsNull()
        => Assert.Null(SshSettingsBuilder.CertificatePathFor(" "));

    [Fact]
    public void StageTimeoutClassification_RequiresLinkedStageToken()
    {
        using var timeout = new CancellationTokenSource();
        using var caller = new CancellationTokenSource();
        using var stage = CancellationTokenSource.CreateLinkedTokenSource(
            caller.Token, timeout.Token);
        timeout.Cancel();

        Assert.True(WorkspaceConnection.ShouldTranslateStageTimeout(
            new OperationCanceledException(stage.Token),
            timeout.Token, caller.Token, stage.Token));
    }

    [Fact]
    public void StageTimeoutClassification_DoesNotStealProviderCancellationAfterTimerFires()
    {
        using var timeout = new CancellationTokenSource();
        using var caller = new CancellationTokenSource();
        using var provider = new CancellationTokenSource();
        using var stage = CancellationTokenSource.CreateLinkedTokenSource(
            caller.Token, timeout.Token);
        provider.Cancel();
        timeout.Cancel();

        Assert.False(WorkspaceConnection.ShouldTranslateStageTimeout(
            new OperationCanceledException(provider.Token),
            timeout.Token, caller.Token, stage.Token));
        Assert.False(WorkspaceConnection.ShouldTranslateStageTimeout(
            new OperationCanceledException(),
            timeout.Token, caller.Token, stage.Token));
    }

    [Fact]
    public void StageTimeoutClassification_CallerCancellationWins()
    {
        using var timeout = new CancellationTokenSource();
        using var caller = new CancellationTokenSource();
        using var stage = CancellationTokenSource.CreateLinkedTokenSource(
            caller.Token, timeout.Token);
        timeout.Cancel();
        caller.Cancel();

        Assert.False(WorkspaceConnection.ShouldTranslateStageTimeout(
            new OperationCanceledException(stage.Token),
            timeout.Token, caller.Token, stage.Token));
    }

    [Fact]
    public async Task WorkspaceCredentials_NeverCompletingProvider_ObservesDeadlineToken()
    {
        var keyPath = WriteEncryptedPemMarker();
        try
        {
            var config = CreateConfig(keyPath);
            var never = new TaskCompletionSource<string>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                SshSettingsBuilder.BuildExplicitClientSettingsIfNeededAsync(
                    config, _ => never.Task, deadline.Token));
        }
        finally
        {
            File.Delete(keyPath);
        }
    }

    [Fact]
    public async Task WorkspaceCredentials_ProviderCancellation_IsNotReclassified()
    {
        var keyPath = WriteEncryptedPemMarker();
        try
        {
            var config = CreateConfig(keyPath);
            var providerCancellation = new CancellationToken(canceled: true);

            var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                SshSettingsBuilder.BuildExplicitClientSettingsIfNeededAsync(
                    config,
                    _ => Task.FromCanceled<string>(providerCancellation),
                    CancellationToken.None));

            Assert.Equal(providerCancellation, exception.CancellationToken);
        }
        finally
        {
            File.Delete(keyPath);
        }
    }

    [Fact]
    public async Task SshPtyCredentials_NeverCompletingProvider_ObservesDeadlineToken()
    {
        // The ssh:// PTY overload had no token at all: a passphrase prompt nobody answered
        // held the PTY pending forever.
        var keyPath = WriteEncryptedPemMarker();
        try
        {
            var config = CreateSshConfig(keyPath);
            var never = new TaskCompletionSource<string>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                SshSettingsBuilder.BuildExplicitClientSettingsIfNeededAsync(
                    config, _ => never.Task, deadline.Token));
        }
        finally
        {
            File.Delete(keyPath);
        }
    }

    [Fact]
    public async Task SshPtyTransport_UnansweredPrompt_FailsThePtyWithinThePromptBudget()
    {
        // An ssh:// PTY gives up on an unanswered credential prompt with a clear error — on the
        // PROMPT budget, which bounds a person, not the machine budget for the handshake.
        var keyPath = WriteEncryptedPemMarker();
        try
        {
            var never = new TaskCompletionSource<string>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            using var transport = new SshPtyTransport(CreateSshConfig(keyPath))
            {
                PasswordProvider = _ => never.Task,
                CredentialPromptTimeoutMs = 100,
                ConnectOverride = NeverConnects,
            };

            var ex = await Assert.ThrowsAsync<TimeoutException>(() =>
                transport.StartAsync(new TransportStartOptions { Command = "sh", Cols = 80, Rows = 24 }));

            Assert.Contains("not answered", ex.Message);
            Assert.Contains("example.invalid", ex.Message);
            Assert.IsType<CredentialPromptTimeoutException>(ex.InnerException);
        }
        finally
        {
            File.Delete(keyPath);
        }
    }

    [Fact]
    public async Task SshPtyTransport_MachineBudget_DoesNotCutOffAPersonWhoIsStillTyping()
    {
        // The regression this guards: a single 15s budget covered TCP + handshake AND the
        // dialog, so a password typed at second 16 was abandoned while the dialog stayed up.
        // Here the machine budget is 100ms and the person takes 400ms; the answer must still
        // be collected, because the machine clock stops while the prompt is on screen.
        var keyPath = WriteEncryptedPemMarker();
        try
        {
            var answered = false;
            using var transport = new SshPtyTransport(CreateSshConfig(keyPath))
            {
                PasswordProvider = async _ =>
                {
                    await Task.Delay(400);
                    answered = true;
                    return "passphrase";
                },
                AuthTimeoutMs = 100,
                CredentialPromptTimeoutMs = 60_000,
                ConnectOverride = NeverConnects,
            };

            // Whatever the stand-in connect then does (the resumed
            // 100ms machine budget expiring) it is not the prompt being abandoned.
            var ex = await Record.ExceptionAsync(() =>
                transport.StartAsync(new TransportStartOptions { Command = "sh", Cols = 80, Rows = 24 }));

            Assert.True(answered, "the prompt was abandoned before the person answered");
            Assert.NotNull(ex);
            Assert.DoesNotContain("not answered", ex!.Message);
        }
        finally
        {
            File.Delete(keyPath);
        }
    }

    [Fact]
    public async Task SshPtyTransport_MachineBudget_StillBoundsTheHandshake()
    {
        // With no prompt in the way, the machine budget is what fails an unreachable host.
        var keyPath = WriteEncryptedPemMarker();
        try
        {
            using var transport = new SshPtyTransport(CreateSshConfig(keyPath))
            {
                PasswordProvider = _ => Task.FromResult("passphrase"),
                AuthTimeoutMs = 1,
                ConnectOverride = NeverConnects,
            };

            // Unconditional: the machine budget MUST be what fails this, as a TimeoutException
            // naming it. `Assert.NotNull(ex)` alone passed on any exception — an ignored budget
            // that failed later for an unrelated reason was indistinguishable from a bounded one.
            var timeout = await Assert.ThrowsAsync<TimeoutException>(() =>
                transport.StartAsync(new TransportStartOptions { Command = "sh", Cols = 80, Rows = 24 }));

            Assert.Contains("did not complete", timeout.Message);
        }
        finally
        {
            File.Delete(keyPath);
        }
    }

    [Fact]
    public void SshPtyTransport_PromptBudget_IsForAPerson_NotTheMachineFigure()
    {
        using var transport = new SshPtyTransport(new SshTransportConfig { Hostname = "example.invalid" });

        Assert.Equal(CredentialPrompter.DefaultPromptTimeoutMs, transport.CredentialPromptTimeoutMs);
        Assert.True(transport.CredentialPromptTimeoutMs >= 120_000,
            "a credential prompt bounds a human; minutes, not a handshake budget");
        Assert.True(transport.CredentialPromptTimeoutMs > transport.AuthTimeoutMs);
    }

    // --- CredentialPrompter: the one place every prompt is bounded --------------------

    [Fact]
    public async Task CredentialPrompter_CancellableProvider_GetsATokenThatFiresAtThePromptBudget()
    {
        // The token is what lets a dialog take itself down when the budget expires; the legacy
        // shape can only be abandoned.
        var tokenFired = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var prompter = new CredentialPrompter(
            (prompt, ct) =>
            {
                var answer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                ct.Register(() =>
                {
                    tokenFired.TrySetResult(true);
                    answer.TrySetCanceled(ct);
                });
                return answer.Task;
            },
            promptTimeoutMs: 100,
            machineDeadline: null);

        await Assert.ThrowsAsync<CredentialPromptTimeoutException>(
            () => prompter.PromptAsync("Password for x:", CancellationToken.None));

        Assert.True(await tokenFired.Task.WaitAsync(TestTimeouts.Hang));
    }

    [Fact]
    public async Task CredentialPrompter_SuspendsTheMachineDeadlineWhileThePersonAnswers()
    {
        // The person's 400ms passes on the deadline's own clock: the verdict is the suspension's,
        // not whether a loaded machine reached the prompt inside a 100ms real-time budget.
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        using var machine = new ConnectDeadline(TimeSpan.FromMilliseconds(100), clock);
        var prompter = new CredentialPrompter(
            async (_, _) => { clock.Advance(TimeSpan.FromMilliseconds(400)); await Task.Yield(); return "secret"; },
            promptTimeoutMs: 60_000,
            machineDeadline: machine);

        var answer = await prompter.PromptAsync("Password for x:", machine.Token);

        Assert.Equal("secret", answer);
        Assert.False(machine.IsExpired);
        Assert.False(machine.IsSuspended);
    }

    [Fact]
    public async Task CredentialPrompter_SuspendsTheOuterConnectDeadlineToo()
    {
        // The workspace path nests two machine clocks: this stage's ssh:connect budget inside the
        // manager's whole-connect budget (120s SSH / 180s WSL). Suspending only the stage left the
        // outer one running, so answering the dialog at ~115s of a 120s connect failed the
        // connection while the dialog was still on screen — and the advertised 180s prompt budget
        // was unreachable. A clock that is not suspended is a clock that can kill the answer.
        // Driven by a fake clock and gates, not wall time: the person "answers" only after the
        // clock has been advanced far past BOTH budgets, so a clock left running must expire.
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        using var stage = new ConnectDeadline(TimeSpan.FromMilliseconds(100), clock);
        using var connect = new ConnectDeadline(TimeSpan.FromMilliseconds(150), clock);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answerGate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var prompter = CredentialPrompter.Create(
            legacyProvider: null,
            cancellableProvider: (_, _) => { asked.TrySetResult(); return answerGate.Task; },
            promptTimeoutMs: 60_000,
            machineDeadline: stage,
            outerDeadline: connect);

        var pending = prompter!.PromptAsync("Password for x:", CancellationToken.None);
        await asked.Task.WaitAsync(TestTimeouts.Hang);
        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.True(stage.IsSuspended);
        Assert.True(connect.IsSuspended);
        answerGate.SetResult("secret");

        var answer = await pending.WaitAsync(TestTimeouts.Hang);

        Assert.Equal("secret", answer);
        Assert.False(stage.IsExpired);
        Assert.False(connect.IsExpired);
        Assert.False(stage.IsSuspended);
        Assert.False(connect.IsSuspended);
    }

    [Fact]
    public async Task CredentialPrompter_CallerCancellation_IsNotReportedAsAnUnansweredPrompt()
    {
        var never = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var prompter = new CredentialPrompter((_, _) => never.Task, promptTimeoutMs: 60_000, machineDeadline: null);
        using var caller = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => prompter.PromptAsync("Password for x:", caller.Token));

        Assert.IsNotType<CredentialPromptTimeoutException>(ex);
    }

    [Fact]
    public async Task CredentialPrompter_PrefersTheCancellableProvider_AndIsNullWithNeither()
    {
        Assert.Null(CredentialPrompter.Create(null, null, 1_000, null));

        var legacyCalled = false;
        var cancellableCalled = false;
        var prompter = CredentialPrompter.Create(
            _ => { legacyCalled = true; return Task.FromResult("legacy"); },
            (_, _) => { cancellableCalled = true; return Task.FromResult("cancellable"); },
            1_000, null);

        var answer = await prompter!.PromptAsync("p", CancellationToken.None);

        Assert.Equal("cancellable", answer);
        Assert.True(cancellableCalled);
        Assert.False(legacyCalled);
    }

    [Fact]
    public async Task SshPtyTransport_CallerCancellation_IsNotReportedAsATimeout()
    {
        var keyPath = WriteEncryptedPemMarker();
        try
        {
            var never = new TaskCompletionSource<string>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            using var transport = new SshPtyTransport(CreateSshConfig(keyPath))
            {
                PasswordProvider = _ => never.Task,
                AuthTimeoutMs = 60_000,
                ConnectOverride = NeverConnects,
            };
            using var caller = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                transport.StartAsync(new TransportStartOptions { Command = "sh", Cols = 80, Rows = 24 }, caller.Token));
        }
        finally
        {
            File.Delete(keyPath);
        }
    }

    [Fact]
    public void SshPtyTransport_AuthBudget_MatchesTheWorkspaceSshAuthStage()
    {
        using var transport = new SshPtyTransport(new SshTransportConfig { Hostname = "example.invalid" });
        Assert.Equal(WorkspaceConnection.SshAuthTimeoutMs, transport.AuthTimeoutMs);
    }

    private static WorkspaceTransportConfig CreateConfig(string keyPath) => new()
    {
        Hostname = "example.invalid",
        AuthMethod = SshAuthMethod.KeyFile,
        IdentityFiles = [keyPath]
    };

    /// <summary>
    /// Stands in for the network: a connect that never completes but honours the machine-deadline
    /// token, so these tests exercise the two clocks without a DNS lookup. The real connect to an
    /// unresolvable host was not reliably fast and kept the test host alive after the run.
    /// </summary>
    private static Task NeverConnects(CancellationToken ct) => Task.Delay(Timeout.Infinite, ct);

    private static SshTransportConfig CreateSshConfig(string keyPath) => new()
    {
        Hostname = "example.invalid",
        AuthMethod = SshAuthMethod.KeyFile,
        IdentityFiles = [keyPath]
    };

    private static string WriteEncryptedPemMarker()
    {
        var path = Path.GetTempFileName();
        File.WriteAllLines(path,
        [
            "-----BEGIN RSA PRIVATE KEY-----",
            "Proc-Type: 4,ENCRYPTED",
            "DEK-Info: AES-256-CBC,00000000000000000000000000000000",
            "-----END RSA PRIVATE KEY-----"
        ]);
        return path;
    }
}
