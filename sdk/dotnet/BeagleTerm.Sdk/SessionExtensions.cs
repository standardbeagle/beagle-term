using System.Text.Json;

namespace BeagleTerm.Sdk;

/// <summary>
/// Session information returned by <see cref="SessionExtensions.GetSessionInfoAsync"/>.
/// </summary>
public sealed record SessionInfo(string SessionId, string SocketPath, int ConnectedClients);

/// <summary>
/// Extension methods for terminal session introspection.
/// </summary>
public static class SessionExtensions
{
    /// <summary>
    /// Gets information about the current terminal session.
    /// </summary>
    public static async Task<SessionInfo> GetSessionInfoAsync(this TerminalClient client,
        CancellationToken cancellationToken = default)
    {
        var result = await client.SendRequestAsync("session.info", cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        return new SessionInfo(
            SessionId: result.GetProperty("sessionId").GetString()
                ?? throw new JsonException("Missing 'sessionId' in session.info response"),
            SocketPath: result.GetProperty("socketPath").GetString()
                ?? throw new JsonException("Missing 'socketPath' in session.info response"),
            ConnectedClients: result.GetProperty("connectedClients").GetInt32()
        );
    }
}
