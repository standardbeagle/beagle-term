using System.Text.Json;

namespace BeagleTerm.Sdk;

/// <summary>
/// Extension methods for background process management.
/// </summary>
public static class BackgroundExtensions
{
    /// <summary>
    /// Starts a background process managed by the terminal host.
    /// </summary>
    /// <param name="client">The terminal client.</param>
    /// <param name="command">Command to execute.</param>
    /// <param name="args">Optional command arguments.</param>
    /// <param name="cwd">Optional working directory.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A unique request ID for the background process.</returns>
    public static async Task<string> StartBackgroundAsync(this TerminalClient client,
        string command, string[]? args = null, string? cwd = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(command);

        var result = await client.SendRequestAsync("background.start", new
        {
            command,
            args,
            cwd
        }, cancellationToken).ConfigureAwait(false);

        return result.GetProperty("requestId").GetString()
            ?? throw new JsonException("Missing 'requestId' in background.start response");
    }
}
