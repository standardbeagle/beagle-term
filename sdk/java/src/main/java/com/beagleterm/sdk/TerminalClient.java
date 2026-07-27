package com.beagleterm.sdk;

import com.fasterxml.jackson.databind.JsonNode;
import com.fasterxml.jackson.databind.ObjectMapper;

import java.io.BufferedReader;
import java.io.IOException;
import java.io.InputStreamReader;
import java.io.OutputStream;
import java.net.StandardProtocolFamily;
import java.net.UnixDomainSocketAddress;
import java.nio.channels.Channels;
import java.nio.channels.SocketChannel;
import java.nio.charset.StandardCharsets;
import java.time.Duration;
import java.util.Map;
import java.util.Objects;
import java.util.concurrent.CompletableFuture;
import java.util.concurrent.ConcurrentHashMap;
import java.util.concurrent.CopyOnWriteArrayList;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicBoolean;
import java.util.concurrent.atomic.AtomicLong;
import java.util.function.Consumer;

/**
 * Client for the BeagleTerm Terminal Socket Protocol.
 *
 * <p>Connects to the terminal host over a Unix domain socket using JSON-RPC 2.0
 * with newline-delimited JSON framing. Uses Java 21 virtual threads for the
 * asynchronous read loop.</p>
 *
 * <p>Usage:</p>
 * <pre>{@code
 * try (var client = TerminalClient.connect()) {
 *     SessionInfo info = client.sessionInfo();
 *     System.out.println("Session: " + info.sessionId());
 * }
 * }</pre>
 *
 * @see IframeClient
 * @see EventClient
 * @see BackgroundClient
 */
public final class TerminalClient implements AutoCloseable {

    /** Environment variable for the Unix domain socket path. */
    public static final String ENV_SOCKET = "BEAGLE_TERMINAL_SOCKET";

    /** Environment variable for the authentication key. */
    public static final String ENV_AUTH = "BEAGLE_TERMINAL_AUTH";

    /** Default timeout for RPC calls. */
    private static final Duration DEFAULT_TIMEOUT = Duration.ofSeconds(30);

    private final SocketChannel channel;
    private final ObjectMapper mapper;
    private final OutputStream outputStream;
    private final AtomicLong nextId = new AtomicLong(1);
    private final ConcurrentHashMap<Long, CompletableFuture<JsonNode>> pendingRequests = new ConcurrentHashMap<>();
    private final ConcurrentHashMap<String, CopyOnWriteArrayList<Consumer<JsonNode>>> notificationHandlers = new ConcurrentHashMap<>();
    private final AtomicBoolean closed = new AtomicBoolean(false);
    private final Thread readThread;
    private volatile Throwable readLoopError;

    private TerminalClient(SocketChannel channel, ObjectMapper mapper) {
        this.channel = channel;
        this.mapper = mapper;
        this.outputStream = Channels.newOutputStream(channel);
        this.readThread = Thread.ofVirtual()
                .name("beagleterm-read-loop")
                .start(this::readLoop);
    }

    /**
     * Connects to the terminal host using environment variables.
     *
     * <p>Reads {@code BEAGLE_TERMINAL_SOCKET} for the socket path and
     * {@code BEAGLE_TERMINAL_AUTH} for the authentication key, then connects
     * and authenticates.</p>
     *
     * @return an authenticated TerminalClient
     * @throws TerminalException if environment variables are missing, connection fails,
     *                           or authentication fails
     */
    public static TerminalClient connect() {
        String socketPath = System.getenv(ENV_SOCKET);
        String authKey = System.getenv(ENV_AUTH);

        if (socketPath == null || socketPath.isEmpty()) {
            throw new TerminalException(
                    JsonRpc.INTERNAL_ERROR,
                    "Environment variable %s is not set".formatted(ENV_SOCKET)
            );
        }
        if (authKey == null || authKey.isEmpty()) {
            throw new TerminalException(
                    JsonRpc.INTERNAL_ERROR,
                    "Environment variable %s is not set".formatted(ENV_AUTH)
            );
        }

        return connect(socketPath, authKey);
    }

    /**
     * Connects to the terminal host at the given socket path and authenticates.
     *
     * @param socketPath the filesystem path to the Unix domain socket
     * @param authKey    the authentication key
     * @return an authenticated TerminalClient
     * @throws TerminalException if connection or authentication fails
     */
    public static TerminalClient connect(String socketPath, String authKey) {
        Objects.requireNonNull(socketPath, "socketPath must not be null");
        Objects.requireNonNull(authKey, "authKey must not be null");

        try {
            var address = UnixDomainSocketAddress.of(socketPath);
            var channel = SocketChannel.open(StandardProtocolFamily.UNIX);
            channel.connect(address);

            var mapper = new ObjectMapper();
            var client = new TerminalClient(channel, mapper);

            try {
                client.authenticate(authKey);
            } catch (Exception e) {
                client.close();
                throw e;
            }

            return client;
        } catch (TerminalException e) {
            throw e;
        } catch (IOException e) {
            throw new TerminalException(
                    "Failed to connect to %s".formatted(socketPath), e
            );
        }
    }

    /**
     * Creates a TerminalClient from an already-connected SocketChannel.
     * The caller is responsible for authentication.
     *
     * <p>This is primarily intended for testing.</p>
     *
     * @param channel a connected SocketChannel
     * @param mapper  the ObjectMapper to use for JSON serialization
     * @return a new TerminalClient wrapping the channel
     */
    static TerminalClient fromChannel(SocketChannel channel, ObjectMapper mapper) {
        return new TerminalClient(channel, mapper);
    }

    /**
     * Sends the auth request with the given key.
     */
    private void authenticate(String authKey) {
        send("auth", Map.of("key", authKey));
    }

    /**
     * Retrieves information about the current terminal session.
     *
     * @return the session information
     * @throws TerminalException if the call fails
     */
    public SessionInfo sessionInfo() {
        JsonNode result = send("session.info", null);
        try {
            return mapper.treeToValue(result, SessionInfo.class);
        } catch (Exception e) {
            throw new TerminalException("Failed to parse session info", e);
        }
    }

    /**
     * Sends a JSON-RPC request and waits for the response with the default timeout.
     *
     * @param method the RPC method name
     * @param params the method parameters, or null
     * @return the result JsonNode from the response
     * @throws TerminalException if the call fails or times out
     */
    public JsonNode send(String method, Object params) {
        return send(method, params, DEFAULT_TIMEOUT);
    }

    /**
     * Sends a JSON-RPC request and waits for the response with a custom timeout.
     *
     * @param method  the RPC method name
     * @param params  the method parameters, or null
     * @param timeout the maximum time to wait for a response
     * @return the result JsonNode from the response
     * @throws TerminalException if the call fails or times out
     */
    public JsonNode send(String method, Object params, Duration timeout) {
        ensureOpen();

        long id = nextId.getAndIncrement();
        var future = new CompletableFuture<JsonNode>();
        pendingRequests.put(id, future);

        try {
            var request = JsonRpc.Request.of(method, params, id);
            byte[] bytes = mapper.writeValueAsBytes(request);

            synchronized (outputStream) {
                outputStream.write(bytes);
                outputStream.write('\n');
                outputStream.flush();
            }

            return future.get(timeout.toMillis(), TimeUnit.MILLISECONDS);
        } catch (TerminalException e) {
            throw e;
        } catch (java.util.concurrent.ExecutionException e) {
            if (e.getCause() instanceof TerminalException te) {
                throw te;
            }
            throw new TerminalException("RPC call to '%s' failed".formatted(method), e.getCause());
        } catch (java.util.concurrent.TimeoutException e) {
            pendingRequests.remove(id);
            throw new TerminalException(
                    JsonRpc.INTERNAL_ERROR,
                    "RPC call to '%s' timed out after %s".formatted(method, timeout)
            );
        } catch (Exception e) {
            pendingRequests.remove(id);
            throw new TerminalException("RPC call to '%s' failed".formatted(method), e);
        }
    }

    /**
     * Registers a handler for a specific JSON-RPC notification method.
     *
     * @param method  the notification method to handle (e.g., "event.delivery", "iframe.message")
     * @param handler a consumer that receives the notification params
     */
    public void onNotification(String method, Consumer<JsonNode> handler) {
        Objects.requireNonNull(method, "method must not be null");
        Objects.requireNonNull(handler, "handler must not be null");
        notificationHandlers
                .computeIfAbsent(method, key -> new CopyOnWriteArrayList<>())
                .add(handler);
    }

    /**
     * Removes a previously registered notification handler.
     *
     * @param method  the notification method
     * @param handler the handler to remove
     */
    public void removeNotificationHandler(String method, Consumer<JsonNode> handler) {
        var handlers = notificationHandlers.get(method);
        if (handlers != null) {
            handlers.remove(handler);
        }
    }

    /**
     * Returns the ObjectMapper used by this client for JSON serialization.
     */
    ObjectMapper objectMapper() {
        return mapper;
    }

    /**
     * Returns true if this client is still connected and open.
     */
    public boolean isOpen() {
        return !closed.get() && channel.isOpen();
    }

    @Override
    public void close() {
        if (closed.compareAndSet(false, true)) {
            // Complete all pending requests with an error
            var error = new TerminalException(JsonRpc.INTERNAL_ERROR, "Client closed");
            pendingRequests.forEach((id, future) -> future.completeExceptionally(error));
            pendingRequests.clear();

            try {
                channel.close();
            } catch (IOException e) {
                // Suppress close errors
            }

            readThread.interrupt();
        }
    }

    /**
     * The read loop runs on a virtual thread and processes incoming messages.
     * Responses are dispatched to pending request futures.
     * Notifications are dispatched to registered handlers.
     */
    private void readLoop() {
        try (var reader = new BufferedReader(
                new InputStreamReader(Channels.newInputStream(channel), StandardCharsets.UTF_8))) {
            String line;
            while (!closed.get() && (line = reader.readLine()) != null) {
                if (line.isBlank()) {
                    continue;
                }
                processMessage(line);
            }
        } catch (IOException e) {
            if (!closed.get()) {
                readLoopError = e;
                // Fail all pending requests
                var error = new TerminalException("Connection lost", e);
                pendingRequests.forEach((id, future) -> future.completeExceptionally(error));
                pendingRequests.clear();
            }
        }
    }

    /**
     * Parses a single line of JSON and dispatches it as a response or notification.
     */
    private void processMessage(String line) {
        try {
            var raw = mapper.readValue(line, JsonRpc.RawMessage.class);

            if (raw.isResponse()) {
                dispatchResponse(raw);
            } else if (raw.isNotification()) {
                dispatchNotification(raw.toNotification());
            }
            // Silently ignore malformed messages that are neither response nor notification
        } catch (Exception e) {
            // Log-worthy but not fatal: skip malformed messages
        }
    }

    /**
     * Completes the pending future for a response message.
     */
    private void dispatchResponse(JsonRpc.RawMessage raw) {
        var future = pendingRequests.remove(raw.id());
        if (future == null) {
            return; // No pending request for this ID; ignore
        }

        if (raw.error() != null) {
            future.completeExceptionally(new TerminalException(raw.error()));
        } else {
            future.complete(raw.result());
        }
    }

    /**
     * Dispatches a notification to all registered handlers for its method.
     */
    private void dispatchNotification(JsonRpc.Notification notification) {
        var handlers = notificationHandlers.get(notification.method());
        if (handlers != null) {
            for (var handler : handlers) {
                try {
                    handler.accept(notification.params());
                } catch (Exception e) {
                    // Handler errors are swallowed to prevent disrupting the read loop
                }
            }
        }
    }

    private void ensureOpen() {
        if (closed.get()) {
            throw new TerminalException(JsonRpc.INTERNAL_ERROR, "Client is closed");
        }
        if (readLoopError != null) {
            throw new TerminalException("Connection lost", readLoopError);
        }
    }
}
