using GitHub.Copilot.SDK;

namespace BeagleTerm.Copilot;

/// <summary>
/// Production <see cref="ICopilotClient"/> — a thin forwarder over the real GitHub
/// Copilot SDK <see cref="CopilotClient"/>. This is the ONLY place that news up the
/// SDK client, so tests can bypass it entirely via CopilotService's client factory.
/// </summary>
internal sealed class SdkCopilotClient : ICopilotClient
{
    private readonly CopilotClient _client;

    public SdkCopilotClient()
    {
        var cliPath = ResolveCopilotCliPath();
        var options = cliPath != null ? new CopilotClientOptions { CliPath = cliPath } : null;
        _client = new CopilotClient(options);
    }

    public Task StartAsync(CancellationToken cancellationToken = default) =>
        _client.StartAsync(cancellationToken);

    public async Task<ICopilotSession> CreateSessionAsync(SessionConfig config, CancellationToken cancellationToken = default)
    {
        var session = await _client.CreateSessionAsync(config, cancellationToken).ConfigureAwait(false);
        return new SdkCopilotSession(session);
    }

    public Task<List<ModelInfo>> ListModelsAsync(CancellationToken cancellationToken = default) =>
        _client.ListModelsAsync(cancellationToken);

    public Task<GetAuthStatusResponse> GetAuthStatusAsync(CancellationToken cancellationToken = default) =>
        _client.GetAuthStatusAsync(cancellationToken);

    public ValueTask DisposeAsync() => _client.DisposeAsync();

    /// <summary>
    /// Resolves the copilot CLI binary path. Checks BEAGLE_COPILOT_PATH env var first,
    /// then searches PATH. Returns null to let the SDK use its default (bundled) path.
    /// </summary>
    private static string? ResolveCopilotCliPath()
    {
        var envPath = Environment.GetEnvironmentVariable("BEAGLE_COPILOT_PATH");
        if (!string.IsNullOrEmpty(envPath) && File.Exists(envPath))
            return envPath;

        var exeName = OperatingSystem.IsWindows() ? "copilot.exe" : "copilot";
        var pathDirs = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator);
        foreach (var dir in pathDirs)
        {
            var candidate = Path.Combine(dir, exeName);
            if (File.Exists(candidate))
                return candidate;
        }

        return null;
    }
}

/// <summary>Production <see cref="ICopilotSession"/> — thin forwarder over the real SDK session.</summary>
internal sealed class SdkCopilotSession(CopilotSession session) : ICopilotSession
{
    public IDisposable On(SessionEventHandler handler) => session.On(handler);

    public async Task SendAsync(MessageOptions options, CancellationToken cancellationToken = default) =>
        await session.SendAsync(options, cancellationToken).ConfigureAwait(false);

    public Task AbortAsync(CancellationToken cancellationToken = default) =>
        session.AbortAsync(cancellationToken);

    public ValueTask DisposeAsync() => session.DisposeAsync();
}
