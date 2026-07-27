package com.beagleterm.sdk;

import com.fasterxml.jackson.databind.JsonNode;

import java.util.HashMap;
import java.util.Map;
import java.util.Objects;
import java.util.function.Consumer;

/**
 * Client for iframe overlay operations in the BeagleTerm terminal.
 *
 * <p>Wraps a {@link TerminalClient} to provide typed methods for requesting,
 * releasing, and communicating with iframe overlays.</p>
 *
 * <p>Usage:</p>
 * <pre>{@code
 * try (var client = TerminalClient.connect()) {
 *     var iframe = new IframeClient(client);
 *     iframe.requestSrcDoc("<h1>Hello</h1>", "Greeting");
 *     iframe.onMessage(data -> System.out.println("Got: " + data));
 *     // ... later
 *     iframe.release();
 * }
 * }</pre>
 */
public final class IframeClient {

    private final TerminalClient client;

    /**
     * Creates an IframeClient wrapping the given TerminalClient.
     *
     * @param client the underlying terminal client
     */
    public IframeClient(TerminalClient client) {
        this.client = Objects.requireNonNull(client, "client must not be null");
    }

    /**
     * Requests an iframe overlay with inline HTML content (srcdoc mode).
     *
     * @param content the HTML content to display
     * @param title   an optional title for the overlay, may be null
     * @throws TerminalException if the request fails
     */
    public void requestSrcDoc(String content, String title) {
        Objects.requireNonNull(content, "content must not be null");
        Map<String, Object> params = new HashMap<>();
        params.put("mode", "srcdoc");
        params.put("content", content);
        if (title != null) {
            params.put("title", title);
        }
        client.send("iframe.request", params);
    }

    /**
     * Requests an iframe overlay pointing to a localhost URL (src mode).
     *
     * @param url   the localhost URL to load
     * @param title an optional title for the overlay, may be null
     * @throws TerminalException if the request fails
     */
    public void requestSrc(String url, String title) {
        Objects.requireNonNull(url, "url must not be null");
        Map<String, Object> params = new HashMap<>();
        params.put("mode", "src");
        params.put("url", url);
        if (title != null) {
            params.put("title", title);
        }
        client.send("iframe.request", params);
    }

    /**
     * Releases (closes) the iframe overlay.
     *
     * @throws TerminalException if the request fails
     */
    public void release() {
        client.send("iframe.release", null);
    }

    /**
     * Sends a postMessage to the iframe content.
     *
     * @param data the data to send, must be JSON-serializable
     * @throws TerminalException if the request fails
     */
    public void postMessage(Object data) {
        Objects.requireNonNull(data, "data must not be null");
        client.send("iframe.postMessage", Map.of("data", data));
    }

    /**
     * Registers a handler for messages received from the iframe via postMessage.
     *
     * <p>The handler receives the {@code data} field from {@code iframe.message} notifications.</p>
     *
     * @param handler a consumer that receives the message data
     */
    public void onMessage(Consumer<JsonNode> handler) {
        Objects.requireNonNull(handler, "handler must not be null");
        client.onNotification("iframe.message", params -> {
            if (params != null && params.has("data")) {
                handler.accept(params.get("data"));
            }
        });
    }
}
