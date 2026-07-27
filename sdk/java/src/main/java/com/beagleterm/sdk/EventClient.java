package com.beagleterm.sdk;

import com.fasterxml.jackson.databind.JsonNode;

import java.util.HashMap;
import java.util.Map;
import java.util.Objects;
import java.util.concurrent.ConcurrentHashMap;
import java.util.function.Consumer;

/**
 * Client for the event pub/sub system in BeagleTerm.
 *
 * <p>Wraps a {@link TerminalClient} to provide typed methods for publishing events,
 * subscribing to topics, and handling event deliveries.</p>
 *
 * <p>Usage:</p>
 * <pre>{@code
 * try (var client = TerminalClient.connect()) {
 *     var events = new EventClient(client);
 *     events.subscribe("build.complete", data ->
 *         System.out.println("Build done: " + data));
 *     events.publish("build.start", Map.of("project", "myapp"));
 *     // ... later
 *     events.unsubscribe("build.complete");
 * }
 * }</pre>
 */
public final class EventClient {

    private final TerminalClient client;
    private final ConcurrentHashMap<String, Consumer<JsonNode>> topicHandlers = new ConcurrentHashMap<>();
    private final Consumer<JsonNode> deliveryRouter;

    /**
     * Creates an EventClient wrapping the given TerminalClient.
     *
     * @param client the underlying terminal client
     */
    public EventClient(TerminalClient client) {
        this.client = Objects.requireNonNull(client, "client must not be null");

        // Register a single notification handler that routes deliveries by topic
        this.deliveryRouter = params -> {
            if (params == null || !params.has("topic")) {
                return;
            }
            String topic = params.get("topic").asText();
            var handler = topicHandlers.get(topic);
            if (handler != null) {
                JsonNode data = params.has("data") ? params.get("data") : null;
                handler.accept(data);
            }
        };
        client.onNotification("event.delivery", deliveryRouter);
    }

    /**
     * Publishes an event to all subscribed clients on the given topic.
     *
     * <p>The publishing client does not receive its own event.</p>
     *
     * @param topic the event topic name
     * @param data  the event payload, may be null
     * @throws TerminalException if the publish fails
     */
    public void publish(String topic, Object data) {
        Objects.requireNonNull(topic, "topic must not be null");
        Map<String, Object> params = new HashMap<>();
        params.put("topic", topic);
        if (data != null) {
            params.put("data", data);
        }
        client.send("event.publish", params);
    }

    /**
     * Subscribes to events on a topic and registers a handler for deliveries.
     *
     * <p>Only one handler per topic is supported. Calling subscribe again for the same
     * topic replaces the previous handler.</p>
     *
     * @param topic   the event topic to subscribe to
     * @param handler a consumer that receives the event data when delivered
     * @throws TerminalException if the subscribe call fails
     */
    public void subscribe(String topic, Consumer<JsonNode> handler) {
        Objects.requireNonNull(topic, "topic must not be null");
        Objects.requireNonNull(handler, "handler must not be null");

        client.send("event.subscribe", Map.of("topic", topic));
        topicHandlers.put(topic, handler);
    }

    /**
     * Unsubscribes from events on a topic and removes the handler.
     *
     * @param topic the event topic to unsubscribe from
     * @throws TerminalException if the unsubscribe call fails
     */
    public void unsubscribe(String topic) {
        Objects.requireNonNull(topic, "topic must not be null");

        client.send("event.unsubscribe", Map.of("topic", topic));
        topicHandlers.remove(topic);
    }
}
