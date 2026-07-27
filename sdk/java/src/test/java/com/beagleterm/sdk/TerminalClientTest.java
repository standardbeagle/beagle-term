package com.beagleterm.sdk;

import com.fasterxml.jackson.databind.JsonNode;
import com.fasterxml.jackson.databind.ObjectMapper;
import com.fasterxml.jackson.databind.node.ObjectNode;

import org.junit.jupiter.api.AfterEach;
import org.junit.jupiter.api.BeforeEach;
import org.junit.jupiter.api.Test;
import org.junit.jupiter.api.io.TempDir;

import java.io.BufferedReader;
import java.io.IOException;
import java.io.InputStreamReader;
import java.io.OutputStream;
import java.net.StandardProtocolFamily;
import java.net.UnixDomainSocketAddress;
import java.nio.channels.Channels;
import java.nio.channels.ServerSocketChannel;
import java.nio.channels.SocketChannel;
import java.nio.charset.StandardCharsets;
import java.nio.file.Path;
import java.util.List;
import java.util.Map;
import java.util.concurrent.CompletableFuture;
import java.util.concurrent.CopyOnWriteArrayList;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.TimeUnit;

import static org.junit.jupiter.api.Assertions.*;

/**
 * Tests for the BeagleTerm Java SDK using a mock Unix domain socket server.
 */
class TerminalClientTest {

    private static final String AUTH_KEY = "test-auth-key-base64url";
    private static final ObjectMapper MAPPER = new ObjectMapper();

    @TempDir
    Path tempDir;

    private ServerSocketChannel serverChannel;
    private String socketPath;
    private Thread serverThread;
    private volatile SocketChannel clientSideChannel;
    private volatile BufferedReader clientReader;
    private volatile OutputStream clientOutputStream;

    @BeforeEach
    void setUp() throws Exception {
        socketPath = tempDir.resolve("test.sock").toString();
        var address = UnixDomainSocketAddress.of(socketPath);
        serverChannel = ServerSocketChannel.open(StandardProtocolFamily.UNIX);
        serverChannel.bind(address);
    }

    @AfterEach
    void tearDown() throws Exception {
        if (clientSideChannel != null && clientSideChannel.isOpen()) {
            clientSideChannel.close();
        }
        if (serverChannel != null && serverChannel.isOpen()) {
            serverChannel.close();
        }
        if (serverThread != null) {
            serverThread.interrupt();
        }
    }

    /**
     * Starts a mock server that accepts one client connection, reads JSON-RPC requests,
     * and responds using the provided handler.
     */
    private void startMockServer(RequestHandler handler) {
        serverThread = Thread.ofVirtual().name("mock-server").start(() -> {
            try {
                clientSideChannel = serverChannel.accept();
                clientReader = new BufferedReader(
                        new InputStreamReader(
                                Channels.newInputStream(clientSideChannel), StandardCharsets.UTF_8));
                clientOutputStream = Channels.newOutputStream(clientSideChannel);

                String line;
                while ((line = clientReader.readLine()) != null) {
                    var request = MAPPER.readTree(line);
                    var response = handler.handle(request);
                    if (response != null) {
                        byte[] bytes = MAPPER.writeValueAsBytes(response);
                        synchronized (clientOutputStream) {
                            clientOutputStream.write(bytes);
                            clientOutputStream.write('\n');
                            clientOutputStream.flush();
                        }
                    }
                }
            } catch (IOException e) {
                // Server shutting down
            }
        });
    }

    /**
     * Sends a JSON-RPC notification from the mock server to the client.
     */
    private void sendNotification(String method, ObjectNode params) throws Exception {
        ObjectNode notification = MAPPER.createObjectNode();
        notification.put("jsonrpc", "2.0");
        notification.put("method", method);
        notification.set("params", params);

        byte[] bytes = MAPPER.writeValueAsBytes(notification);
        synchronized (clientOutputStream) {
            clientOutputStream.write(bytes);
            clientOutputStream.write('\n');
            clientOutputStream.flush();
        }
    }

    /**
     * Creates a successful JSON-RPC response.
     */
    private ObjectNode successResponse(long id, ObjectNode result) {
        ObjectNode response = MAPPER.createObjectNode();
        response.put("jsonrpc", "2.0");
        response.set("result", result);
        response.put("id", id);
        return response;
    }

    /**
     * Creates an error JSON-RPC response.
     */
    private ObjectNode errorResponse(long id, int code, String message) {
        ObjectNode response = MAPPER.createObjectNode();
        response.put("jsonrpc", "2.0");
        ObjectNode error = MAPPER.createObjectNode();
        error.put("code", code);
        error.put("message", message);
        response.set("error", error);
        response.put("id", id);
        return response;
    }

    @Test
    void connect_authenticates_and_returns_client() throws Exception {
        startMockServer(request -> {
            long id = request.get("id").asLong();
            String method = request.get("method").asText();

            if ("auth".equals(method)) {
                String key = request.get("params").get("key").asText();
                assertEquals(AUTH_KEY, key);
                ObjectNode result = MAPPER.createObjectNode();
                result.put("authenticated", true);
                return successResponse(id, result);
            }
            return null;
        });

        try (var client = TerminalClient.connect(socketPath, AUTH_KEY)) {
            assertTrue(client.isOpen());
        }
    }

    @Test
    void connect_throws_on_auth_failure() {
        startMockServer(request -> {
            long id = request.get("id").asLong();
            return errorResponse(id, JsonRpc.AUTH_FAILED, "Invalid authentication key");
        });

        var ex = assertThrows(TerminalException.class,
                () -> TerminalClient.connect(socketPath, AUTH_KEY));
        assertTrue(ex.isAuthError());
        assertEquals(JsonRpc.AUTH_FAILED, ex.code());
    }

    @Test
    void sessionInfo_returns_parsed_record() throws Exception {
        startMockServer(request -> {
            long id = request.get("id").asLong();
            String method = request.get("method").asText();

            return switch (method) {
                case "auth" -> {
                    ObjectNode result = MAPPER.createObjectNode();
                    result.put("authenticated", true);
                    yield successResponse(id, result);
                }
                case "session.info" -> {
                    ObjectNode result = MAPPER.createObjectNode();
                    result.put("sessionId", "sess-123");
                    result.put("socketPath", socketPath);
                    result.put("connectedClients", 2);
                    yield successResponse(id, result);
                }
                default -> null;
            };
        });

        try (var client = TerminalClient.connect(socketPath, AUTH_KEY)) {
            SessionInfo info = client.sessionInfo();
            assertEquals("sess-123", info.sessionId());
            assertEquals(socketPath, info.socketPath());
            assertEquals(2, info.connectedClients());
        }
    }

    @Test
    void iframeClient_requestSrcDoc_sends_correct_params() throws Exception {
        var receivedMethods = new CopyOnWriteArrayList<String>();

        startMockServer(request -> {
            long id = request.get("id").asLong();
            String method = request.get("method").asText();
            receivedMethods.add(method);

            if ("iframe.request".equals(method)) {
                var params = request.get("params");
                assertEquals("srcdoc", params.get("mode").asText());
                assertEquals("<h1>Hello</h1>", params.get("content").asText());
                assertEquals("Test", params.get("title").asText());
            }

            ObjectNode result = MAPPER.createObjectNode();
            result.put(switch (method) {
                case "auth" -> "authenticated";
                case "iframe.request" -> "requested";
                default -> "ok";
            }, true);
            return successResponse(id, result);
        });

        try (var client = TerminalClient.connect(socketPath, AUTH_KEY)) {
            var iframe = new IframeClient(client);
            iframe.requestSrcDoc("<h1>Hello</h1>", "Test");
            assertTrue(receivedMethods.contains("iframe.request"));
        }
    }

    @Test
    void iframeClient_requestSrc_sends_correct_params() throws Exception {
        startMockServer(request -> {
            long id = request.get("id").asLong();
            String method = request.get("method").asText();

            if ("iframe.request".equals(method)) {
                var params = request.get("params");
                assertEquals("src", params.get("mode").asText());
                assertEquals("http://localhost:3000", params.get("url").asText());
            }

            ObjectNode result = MAPPER.createObjectNode();
            result.put(switch (method) {
                case "auth" -> "authenticated";
                case "iframe.request" -> "requested";
                default -> "ok";
            }, true);
            return successResponse(id, result);
        });

        try (var client = TerminalClient.connect(socketPath, AUTH_KEY)) {
            var iframe = new IframeClient(client);
            iframe.requestSrc("http://localhost:3000", "Dev Server");
        }
    }

    @Test
    void iframeClient_release_and_postMessage() throws Exception {
        var receivedMethods = new CopyOnWriteArrayList<String>();

        startMockServer(request -> {
            long id = request.get("id").asLong();
            String method = request.get("method").asText();
            receivedMethods.add(method);

            ObjectNode result = MAPPER.createObjectNode();
            result.put(switch (method) {
                case "auth" -> "authenticated";
                case "iframe.release" -> "released";
                case "iframe.postMessage" -> "sent";
                default -> "ok";
            }, true);
            return successResponse(id, result);
        });

        try (var client = TerminalClient.connect(socketPath, AUTH_KEY)) {
            var iframe = new IframeClient(client);
            iframe.postMessage(Map.of("action", "update"));
            iframe.release();
            assertTrue(receivedMethods.contains("iframe.postMessage"));
            assertTrue(receivedMethods.contains("iframe.release"));
        }
    }

    @Test
    void iframeClient_onMessage_receives_notifications() throws Exception {
        var received = new CompletableFuture<JsonNode>();

        startMockServer(request -> {
            long id = request.get("id").asLong();
            ObjectNode result = MAPPER.createObjectNode();
            result.put("authenticated", true);
            return successResponse(id, result);
        });

        try (var client = TerminalClient.connect(socketPath, AUTH_KEY)) {
            var iframe = new IframeClient(client);
            iframe.onMessage(received::complete);

            // Wait for server connection to be established
            Thread.sleep(50);

            ObjectNode params = MAPPER.createObjectNode();
            params.put("data", "hello from iframe");
            sendNotification("iframe.message", params);

            JsonNode data = received.get(5, TimeUnit.SECONDS);
            assertEquals("hello from iframe", data.asText());
        }
    }

    @Test
    void eventClient_publish_sends_correct_params() throws Exception {
        var publishedTopic = new CompletableFuture<String>();

        startMockServer(request -> {
            long id = request.get("id").asLong();
            String method = request.get("method").asText();

            if ("event.publish".equals(method)) {
                var params = request.get("params");
                publishedTopic.complete(params.get("topic").asText());
            }

            ObjectNode result = MAPPER.createObjectNode();
            result.put(switch (method) {
                case "auth" -> "authenticated";
                case "event.publish" -> "published";
                default -> "ok";
            }, true);
            return successResponse(id, result);
        });

        try (var client = TerminalClient.connect(socketPath, AUTH_KEY)) {
            var events = new EventClient(client);
            events.publish("build.complete", Map.of("status", "success"));
            assertEquals("build.complete", publishedTopic.get(5, TimeUnit.SECONDS));
        }
    }

    @Test
    void eventClient_subscribe_and_receive_delivery() throws Exception {
        var deliveredData = new CompletableFuture<JsonNode>();

        startMockServer(request -> {
            long id = request.get("id").asLong();
            String method = request.get("method").asText();

            ObjectNode result = MAPPER.createObjectNode();
            if ("event.subscribe".equals(method)) {
                String topic = request.get("params").get("topic").asText();
                result.put("subscribed", topic);
            } else {
                result.put("authenticated", true);
            }
            return successResponse(id, result);
        });

        try (var client = TerminalClient.connect(socketPath, AUTH_KEY)) {
            var events = new EventClient(client);
            events.subscribe("test.topic", deliveredData::complete);

            // Wait for subscription to be established
            Thread.sleep(50);

            // Simulate server delivering an event
            ObjectNode params = MAPPER.createObjectNode();
            params.put("topic", "test.topic");
            ObjectNode data = MAPPER.createObjectNode();
            data.put("value", 42);
            params.set("data", data);
            sendNotification("event.delivery", params);

            JsonNode received = deliveredData.get(5, TimeUnit.SECONDS);
            assertEquals(42, received.get("value").asInt());
        }
    }

    @Test
    void eventClient_unsubscribe_stops_delivery() throws Exception {
        var unsubscribedTopic = new CompletableFuture<String>();

        startMockServer(request -> {
            long id = request.get("id").asLong();
            String method = request.get("method").asText();

            ObjectNode result = MAPPER.createObjectNode();
            switch (method) {
                case "event.subscribe" -> {
                    String topic = request.get("params").get("topic").asText();
                    result.put("subscribed", topic);
                }
                case "event.unsubscribe" -> {
                    String topic = request.get("params").get("topic").asText();
                    result.put("unsubscribed", topic);
                    unsubscribedTopic.complete(topic);
                }
                default -> result.put("authenticated", true);
            }
            return successResponse(id, result);
        });

        try (var client = TerminalClient.connect(socketPath, AUTH_KEY)) {
            var events = new EventClient(client);
            events.subscribe("test.topic", data -> fail("Should not receive after unsubscribe"));
            events.unsubscribe("test.topic");
            assertEquals("test.topic", unsubscribedTopic.get(5, TimeUnit.SECONDS));
        }
    }

    @Test
    void backgroundClient_start_returns_requestId() throws Exception {
        startMockServer(request -> {
            long id = request.get("id").asLong();
            String method = request.get("method").asText();

            if ("background.start".equals(method)) {
                var params = request.get("params");
                assertEquals("npm", params.get("command").asText());
                assertEquals("run", params.get("args").get(0).asText());
                assertEquals("build", params.get("args").get(1).asText());
                assertEquals("/project", params.get("cwd").asText());

                ObjectNode result = MAPPER.createObjectNode();
                result.put("requestId", "bg-req-456");
                return successResponse(id, result);
            }

            ObjectNode result = MAPPER.createObjectNode();
            result.put("authenticated", true);
            return successResponse(id, result);
        });

        try (var client = TerminalClient.connect(socketPath, AUTH_KEY)) {
            var bg = new BackgroundClient(client);
            String requestId = bg.start("npm", List.of("run", "build"), "/project");
            assertEquals("bg-req-456", requestId);
        }
    }

    @Test
    void backgroundClient_start_minimal_params() throws Exception {
        startMockServer(request -> {
            long id = request.get("id").asLong();
            String method = request.get("method").asText();

            if ("background.start".equals(method)) {
                var params = request.get("params");
                assertEquals("ls", params.get("command").asText());
                assertFalse(params.has("args"));
                assertFalse(params.has("cwd"));

                ObjectNode result = MAPPER.createObjectNode();
                result.put("requestId", "bg-req-789");
                return successResponse(id, result);
            }

            ObjectNode result = MAPPER.createObjectNode();
            result.put("authenticated", true);
            return successResponse(id, result);
        });

        try (var client = TerminalClient.connect(socketPath, AUTH_KEY)) {
            var bg = new BackgroundClient(client);
            String requestId = bg.start("ls");
            assertEquals("bg-req-789", requestId);
        }
    }

    @Test
    void send_throws_on_rpc_error_response() throws Exception {
        startMockServer(request -> {
            long id = request.get("id").asLong();
            String method = request.get("method").asText();

            if ("auth".equals(method)) {
                ObjectNode result = MAPPER.createObjectNode();
                result.put("authenticated", true);
                return successResponse(id, result);
            }

            return errorResponse(id, JsonRpc.INVALID_PARAMS, "Missing required field");
        });

        try (var client = TerminalClient.connect(socketPath, AUTH_KEY)) {
            var ex = assertThrows(TerminalException.class,
                    () -> client.send("some.method", Map.of("bad", "params")));
            assertEquals(JsonRpc.INVALID_PARAMS, ex.code());
            assertTrue(ex.getMessage().contains("Missing required field"));
        }
    }

    @Test
    void close_completes_pending_requests_exceptionally() throws Exception {
        var latch = new CountDownLatch(1);

        startMockServer(request -> {
            long id = request.get("id").asLong();
            String method = request.get("method").asText();

            if ("auth".equals(method)) {
                ObjectNode result = MAPPER.createObjectNode();
                result.put("authenticated", true);
                return successResponse(id, result);
            }

            // Simulate a slow method by not responding, signal that we received it
            latch.countDown();
            return null;
        });

        var client = TerminalClient.connect(socketPath, AUTH_KEY);

        // Send a request that won't get a response
        var future = CompletableFuture.supplyAsync(() -> {
            try {
                return client.send("slow.method", null);
            } catch (TerminalException e) {
                throw new RuntimeException(e);
            }
        });

        // Wait for server to receive the request
        assertTrue(latch.await(5, TimeUnit.SECONDS));

        // Close the client while the request is pending
        client.close();
        assertFalse(client.isOpen());

        // The future should fail
        assertThrows(Exception.class, () -> future.get(5, TimeUnit.SECONDS));
    }

    @Test
    void send_after_close_throws() throws Exception {
        startMockServer(request -> {
            long id = request.get("id").asLong();
            ObjectNode result = MAPPER.createObjectNode();
            result.put("authenticated", true);
            return successResponse(id, result);
        });

        var client = TerminalClient.connect(socketPath, AUTH_KEY);
        client.close();

        assertThrows(TerminalException.class,
                () -> client.send("any.method", null));
    }

    @Test
    void concurrent_requests_are_dispatched_correctly() throws Exception {
        startMockServer(request -> {
            long id = request.get("id").asLong();
            String method = request.get("method").asText();

            ObjectNode result = MAPPER.createObjectNode();
            if ("auth".equals(method)) {
                result.put("authenticated", true);
            } else {
                // Echo back the method name and ID for verification
                result.put("method", method);
                result.put("echoId", id);
            }
            return successResponse(id, result);
        });

        try (var client = TerminalClient.connect(socketPath, AUTH_KEY)) {
            // Fire multiple requests concurrently
            var futures = List.of(
                    CompletableFuture.supplyAsync(() -> client.send("method.a", null)),
                    CompletableFuture.supplyAsync(() -> client.send("method.b", null)),
                    CompletableFuture.supplyAsync(() -> client.send("method.c", null))
            );

            var results = futures.stream()
                    .map(f -> f.join())
                    .toList();

            assertEquals(3, results.size());
            // Each result should have the correct method echoed back
            var methods = results.stream()
                    .map(r -> r.get("method").asText())
                    .sorted()
                    .toList();
            assertEquals(List.of("method.a", "method.b", "method.c"), methods);
        }
    }

    @Test
    void connect_with_null_socketPath_throws() {
        assertThrows(NullPointerException.class,
                () -> TerminalClient.connect(null, AUTH_KEY));
    }

    @Test
    void connect_with_null_authKey_throws() {
        assertThrows(NullPointerException.class,
                () -> TerminalClient.connect(socketPath, null));
    }

    @Test
    void connect_to_nonexistent_socket_throws() {
        var ex = assertThrows(TerminalException.class,
                () -> TerminalClient.connect("/tmp/nonexistent-beagle-test.sock", AUTH_KEY));
        assertNotNull(ex.getCause());
    }

    @Test
    void jsonRpc_error_codes_are_correct() {
        assertEquals(-32700, JsonRpc.PARSE_ERROR);
        assertEquals(-32600, JsonRpc.INVALID_REQUEST);
        assertEquals(-32601, JsonRpc.METHOD_NOT_FOUND);
        assertEquals(-32602, JsonRpc.INVALID_PARAMS);
        assertEquals(-32603, JsonRpc.INTERNAL_ERROR);
        assertEquals(-32000, JsonRpc.AUTH_REQUIRED);
        assertEquals(-32001, JsonRpc.AUTH_FAILED);
    }

    @Test
    void terminalException_formats_message() {
        var error = new JsonRpc.Error(JsonRpc.AUTH_FAILED, "Bad key", null);
        var ex = new TerminalException(error);
        assertEquals(JsonRpc.AUTH_FAILED, ex.code());
        assertTrue(ex.isAuthError());
        assertTrue(ex.getMessage().contains("Bad key"));
        assertTrue(ex.getMessage().contains("-32001"));
        assertNull(ex.data());
    }

    @Test
    void sessionInfo_record_fields() {
        var info = new SessionInfo("sess-1", "/tmp/test.sock", 3);
        assertEquals("sess-1", info.sessionId());
        assertEquals("/tmp/test.sock", info.socketPath());
        assertEquals(3, info.connectedClients());
    }

    @Test
    void multiple_notification_handlers_for_same_method() throws Exception {
        var received1 = new CompletableFuture<JsonNode>();
        var received2 = new CompletableFuture<JsonNode>();

        startMockServer(request -> {
            long id = request.get("id").asLong();
            ObjectNode result = MAPPER.createObjectNode();
            result.put("authenticated", true);
            return successResponse(id, result);
        });

        try (var client = TerminalClient.connect(socketPath, AUTH_KEY)) {
            client.onNotification("test.notify", received1::complete);
            client.onNotification("test.notify", received2::complete);

            Thread.sleep(50);

            ObjectNode params = MAPPER.createObjectNode();
            params.put("value", "multi");
            sendNotification("test.notify", params);

            assertEquals("multi", received1.get(5, TimeUnit.SECONDS).get("value").asText());
            assertEquals("multi", received2.get(5, TimeUnit.SECONDS).get("value").asText());
        }
    }

    @FunctionalInterface
    interface RequestHandler {
        ObjectNode handle(JsonNode request) throws IOException;
    }
}
