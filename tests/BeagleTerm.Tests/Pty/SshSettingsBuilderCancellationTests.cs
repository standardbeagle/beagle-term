using BeagleTerm.Pty.Transport;
using Xunit;

namespace BeagleTerm.Tests.Pty;

public sealed class SshSettingsBuilderCancellationTests
{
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

    private static WorkspaceTransportConfig CreateConfig(string keyPath) => new()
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
