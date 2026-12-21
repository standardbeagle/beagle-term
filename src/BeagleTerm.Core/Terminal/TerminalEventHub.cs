using BeagleTerm.Core.Utilities;
using System.Collections.Concurrent;

namespace BeagleTerm.Terminal;

/// <summary>
/// Pub/sub event hub that broadcasts notifications to subscribed, authenticated socket clients.
/// </summary>
public sealed class TerminalEventHub
{
    private readonly ConcurrentDictionary<string, TerminalSocketClient> _clients;

    public TerminalEventHub(ConcurrentDictionary<string, TerminalSocketClient> clients)
    {
        _clients = clients;
    }

    /// <summary>
    /// Publishes a notification to all authenticated clients subscribed to the given topic.
    /// Optionally excludes a specific connection (e.g., the sender).
    /// </summary>
    public async Task PublishAsync(string topic, object? data, string? excludeConnectionId = null,
        CancellationToken cancellationToken = default)
    {
        var tasks = new List<Task>();

        foreach (var (connectionId, client) in _clients)
        {
            if (!client.IsAuthenticated)
                continue;

            if (excludeConnectionId != null && connectionId == excludeConnectionId)
                continue;

            if (!client.IsSubscribedTo(topic))
                continue;

            tasks.Add(DeliverAsync(client, topic, data, cancellationToken));
        }

        if (tasks.Count > 0)
        {
            await Task.WhenAll(tasks);
        }
    }

    private static async Task DeliverAsync(TerminalSocketClient client, string topic, object? data,
        CancellationToken cancellationToken)
    {
        try
        {
            await client.WriteNotificationAsync("event.delivery", new { topic, data }, cancellationToken);
        }
        catch (Exception ex)
        {
            CoreLog.Note("TerminalEventHub", 
                $"Failed to deliver event '{topic}' to client {client.ConnectionId}: {ex.Message}");
        }
    }
}
