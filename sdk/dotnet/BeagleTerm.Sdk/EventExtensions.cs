using System.Text.Json;

namespace BeagleTerm.Sdk;

/// <summary>
/// Extension methods for the pub/sub event system.
/// </summary>
public static class EventExtensions
{
    /// <summary>
    /// Publishes an event to all subscribers on the given topic.
    /// The publishing client does not receive its own event.
    /// </summary>
    /// <param name="client">The terminal client.</param>
    /// <param name="topic">Event topic name.</param>
    /// <param name="data">Optional JSON-serializable event payload.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public static async Task PublishAsync(this TerminalClient client,
        string topic, object? data = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(topic);

        await client.SendRequestAsync("event.publish", new { topic, data }, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Subscribes to events on a topic and registers a handler for deliveries.
    /// Returns a disposable that unregisters the handler when disposed (but does NOT
    /// unsubscribe from the server -- call <see cref="UnsubscribeAsync"/> for that).
    /// </summary>
    /// <param name="client">The terminal client.</param>
    /// <param name="topic">Event topic to subscribe to.</param>
    /// <param name="handler">Handler invoked with the event data element on delivery.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A disposable that unregisters the local handler.</returns>
    public static async Task<IDisposable> SubscribeAsync(this TerminalClient client,
        string topic, Action<JsonElement> handler, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(topic);
        ArgumentNullException.ThrowIfNull(handler);

        // Register the notification handler first so we don't miss events
        // between the server acknowledging the subscription and us registering.
        var registration = client.OnNotification("event.delivery", paramsElement =>
        {
            if (paramsElement.ValueKind == JsonValueKind.Object
                && paramsElement.TryGetProperty("topic", out var topicElement)
                && topicElement.GetString() == topic)
            {
                if (paramsElement.TryGetProperty("data", out var data))
                {
                    handler(data);
                }
                else
                {
                    handler(default);
                }
            }
        });

        try
        {
            await client.SendRequestAsync("event.subscribe", new { topic }, cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            registration.Dispose();
            throw;
        }

        return registration;
    }

    /// <summary>
    /// Unsubscribes from events on a topic.
    /// </summary>
    /// <param name="client">The terminal client.</param>
    /// <param name="topic">Event topic to unsubscribe from.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public static async Task UnsubscribeAsync(this TerminalClient client,
        string topic, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(topic);

        await client.SendRequestAsync("event.unsubscribe", new { topic }, cancellationToken)
            .ConfigureAwait(false);
    }
}
