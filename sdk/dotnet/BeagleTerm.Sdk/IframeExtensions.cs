using System.Text.Json;

namespace BeagleTerm.Sdk;

/// <summary>
/// Extension methods for iframe overlay management.
/// </summary>
public static class IframeExtensions
{
    /// <summary>
    /// Requests an iframe overlay in srcdoc mode with inline HTML content.
    /// </summary>
    /// <param name="client">The terminal client.</param>
    /// <param name="content">HTML content to display in the iframe.</param>
    /// <param name="title">Optional title for the iframe overlay.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public static async Task RequestSrcDocAsync(this TerminalClient client,
        string content, string? title = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(content);

        await client.SendRequestAsync("iframe.request", new
        {
            mode = "srcdoc",
            content,
            title
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Requests an iframe overlay in src mode with a localhost URL.
    /// </summary>
    /// <param name="client">The terminal client.</param>
    /// <param name="url">Localhost HTTP(S) URL to load in the iframe.</param>
    /// <param name="title">Optional title for the iframe overlay.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public static async Task RequestSrcAsync(this TerminalClient client,
        string url, string? title = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(url);

        await client.SendRequestAsync("iframe.request", new
        {
            mode = "src",
            url,
            title
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Releases (closes) the iframe overlay.
    /// </summary>
    public static async Task ReleaseIframeAsync(this TerminalClient client,
        CancellationToken cancellationToken = default)
    {
        await client.SendRequestAsync("iframe.release", cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Sends a postMessage to the iframe content.
    /// </summary>
    /// <param name="client">The terminal client.</param>
    /// <param name="data">JSON-serializable data to send via postMessage.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public static async Task PostMessageToIframeAsync(this TerminalClient client,
        object data, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(data);

        await client.SendRequestAsync("iframe.postMessage", new { data }, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Registers a handler for iframe postMessage notifications.
    /// Returns a disposable that unregisters the handler when disposed.
    /// </summary>
    /// <param name="client">The terminal client.</param>
    /// <param name="handler">Handler invoked with the message data element.</param>
    public static IDisposable OnIframeMessage(this TerminalClient client, Action<JsonElement> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);

        return client.OnNotification("iframe.message", paramsElement =>
        {
            if (paramsElement.ValueKind == JsonValueKind.Object
                && paramsElement.TryGetProperty("data", out var data))
            {
                handler(data);
            }
            else
            {
                // If params is the data itself (or missing "data" wrapper), pass raw
                handler(paramsElement);
            }
        });
    }
}
