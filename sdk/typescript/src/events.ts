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
 * Per-client, per-topic subscription count.
 *
 * The server tracks subscriptions per TOPIC, not per handler: one `event.subscribe` turns the
 * topic on for the whole connection and one `event.unsubscribe` turns it off. Local handlers are
 * per call. So the server-side half has to be reference-counted here — send `subscribe` for the
 * first local handler on a topic and `unsubscribe` only when the last one is disposed. Without
 * this, disposing one of two sibling subscriptions on the same topic silently went the other
 * quiet, while its handler stayed registered and looked perfectly healthy.
 *
 * `ready` is the in-flight `event.subscribe` so a second subscribe issued before the first has
 * been acknowledged awaits the same request instead of sending its own.
 */
interface TopicState {
  count: number;
  ready: Promise<void>;
}

const topicStates = new WeakMap<TerminalClient, Map<string, TopicState>>();

function statesFor(client: TerminalClient): Map<string, TopicState> {
  let states = topicStates.get(client);
  if (!states) {
    states = new Map();
    topicStates.set(client, states);
  }
  return states;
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
 * @returns A function that removes this subscription's local handler and, when it was the last
 *   local handler on the topic, unsubscribes the topic on the server. The handler is registered
 *   as a private wrapper (it filters by topic), so this is the only thing that can remove it —
 *   `client.off(topic, handler)` would not find it. Calling it twice is a no-op.
 */
export async function subscribe(
  client: TerminalClient,
  topic: string,
  handler: (data: unknown) => void,
): Promise<() => Promise<void>> {
  // Register the local handler for this topic before subscribing on the server
  const wrapper = (params: unknown): void => {
    const p = params as { topic?: string; data?: unknown } | undefined;
    if (p?.topic === topic) {
      handler(p?.data);
    }
  };
  client.on("event.delivery", wrapper);

  const states = statesFor(client);
  let state = states.get(topic);
  if (!state) {
    state = { count: 0, ready: client.request("event.subscribe", { topic }).then(() => undefined) };
    states.set(topic, state);
  }
  state.count++;

  try {
    await state.ready;
  } catch (err) {
    client.off("event.delivery", wrapper);
    state.count--;
    if (state.count === 0 && states.get(topic) === state) states.delete(topic);
    throw err;
  }

  let disposed = false;
  return async () => {
    if (disposed) return;
    disposed = true;
    client.off("event.delivery", wrapper);
    // `state` may have been replaced by an explicit unsubscribe() + re-subscribe in between;
    // only the entry this subscription was counted against is decremented.
    if (states.get(topic) !== state) return;
    state.count--;
    if (state.count > 0) return;
    states.delete(topic);
    await client.request("event.unsubscribe", { topic });
  };
}

/**
 * Unsubscribe from events on a given topic on the server.
 *
 * After unsubscribing, the server will no longer deliver events for this topic.
 * This does NOT remove local handlers: they are private wrappers that only the function
 * returned by `subscribe()` holds a reference to, so call that instead when you want both.
 * It does reset the topic's subscription count, so the next `subscribe()` on the topic
 * re-subscribes on the server rather than assuming it is still on.
 *
 * @param client - The connected TerminalClient.
 * @param topic - The event topic to unsubscribe from.
 */
export async function unsubscribe(client: TerminalClient, topic: string): Promise<void> {
  topicStates.get(client)?.delete(topic);
  await client.request("event.unsubscribe", { topic });
}
