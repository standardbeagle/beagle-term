import type { TerminalClient } from "./client.js";

/**
 * Publish an event to the terminal event hub.
 *
 * All other connected, subscribed clients will receive an `event.delivery`
 * notification. The publishing client is excluded from delivery.
 *
 * @param client - The connected TerminalClient.
 * @param topic - The event topic string.
 * @param data - Optional event payload.
 */
export async function publish(client: TerminalClient, topic: string, data?: unknown): Promise<void> {
  const params: { topic: string; data?: unknown } = { topic };
  if (data !== undefined) {
    params.data = data;
  }
  await client.request("event.publish", params);
}

/**
 * Subscribe to events on a given topic.
 *
 * After subscribing, the client will receive `event.delivery` notifications
 * whenever another client publishes to this topic.
 *
 * @param client - The connected TerminalClient.
 * @param topic - The event topic to subscribe to.
 * @param handler - Callback invoked when an event is delivered for this topic.
 */
export async function subscribe(
  client: TerminalClient,
  topic: string,
  handler: (data: unknown) => void,
): Promise<void> {
  // Register the local handler for this topic before subscribing on the server
  client.on("event.delivery", (params: unknown) => {
    const p = params as { topic?: string; data?: unknown } | undefined;
    if (p?.topic === topic) {
      handler(p?.data);
    }
  });

  await client.request("event.subscribe", { topic });
}

/**
 * Unsubscribe from events on a given topic.
 *
 * After unsubscribing, the server will no longer deliver events for this topic.
 * Note: This does not remove local event handlers. Use `client.off()` if needed.
 *
 * @param client - The connected TerminalClient.
 * @param topic - The event topic to unsubscribe from.
 */
export async function unsubscribe(client: TerminalClient, topic: string): Promise<void> {
  await client.request("event.unsubscribe", { topic });
}
