using GitHub.Copilot.SDK;

namespace BeagleTerm.Copilot;

/// <summary>
/// Injection seam over the GitHub Copilot SDK's <see cref="CopilotClient"/>.
/// Production wraps the real SDK (<see cref="SdkCopilotClient"/>); tests supply a
/// deterministic fake so <see cref="CopilotService"/>'s event-translation and
/// session-lifecycle code can be exercised with no network / no Copilot budget.
///
/// The surface is intentionally minimal — only the members CopilotService actually
/// calls — so the fake stays small and the real adapter stays a thin forwarder.
/// SDK DTO types (SessionConfig, ModelInfo, GetAuthStatusResponse, SessionEvent…)
/// are reused verbatim so the fake feeds the *real* event switch in CopilotService.
/// </summary>
public interface ICopilotClient : IAsyncDisposable
{
    Task StartAsync(CancellationToken cancellationToken = default);

    Task<ICopilotSession> CreateSessionAsync(SessionConfig config, CancellationToken cancellationToken = default);

    Task<List<ModelInfo>> ListModelsAsync(CancellationToken cancellationToken = default);

    Task<GetAuthStatusResponse> GetAuthStatusAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Injection seam over the SDK's <see cref="CopilotSession"/>. The event stream is
/// delivered through the SDK's own <see cref="SessionEventHandler"/> so consumers keep
/// switching on the concrete SDK event classes — the fake constructs those same event
/// objects, which is why CopilotService's real handler code is under test.
/// </summary>
public interface ICopilotSession : IAsyncDisposable
{
    IDisposable On(SessionEventHandler handler);

    Task SendAsync(MessageOptions options, CancellationToken cancellationToken = default);

    Task AbortAsync(CancellationToken cancellationToken = default);
}
