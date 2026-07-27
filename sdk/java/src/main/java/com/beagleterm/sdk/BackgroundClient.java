package com.beagleterm.sdk;

import com.fasterxml.jackson.databind.JsonNode;

import java.util.HashMap;
import java.util.List;
import java.util.Map;
import java.util.Objects;

/**
 * Client for starting background processes in the BeagleTerm terminal.
 *
 * <p>Wraps a {@link TerminalClient} to provide a typed method for launching
 * background commands managed by the terminal host.</p>
 *
 * <p>Usage:</p>
 * <pre>{@code
 * try (var client = TerminalClient.connect()) {
 *     var bg = new BackgroundClient(client);
 *     String requestId = bg.start("npm", List.of("run", "build"), "/project");
 *     System.out.println("Background task: " + requestId);
 * }
 * }</pre>
 */
public final class BackgroundClient {

    private final TerminalClient client;

    /**
     * Creates a BackgroundClient wrapping the given TerminalClient.
     *
     * @param client the underlying terminal client
     */
    public BackgroundClient(TerminalClient client) {
        this.client = Objects.requireNonNull(client, "client must not be null");
    }

    /**
     * Starts a background process managed by the terminal host.
     *
     * @param command the command to execute
     * @param args    command arguments, may be null or empty
     * @param cwd     working directory, may be null for default
     * @return the request ID assigned by the terminal host
     * @throws TerminalException if the request fails
     */
    public String start(String command, List<String> args, String cwd) {
        Objects.requireNonNull(command, "command must not be null");

        Map<String, Object> params = new HashMap<>();
        params.put("command", command);
        if (args != null && !args.isEmpty()) {
            params.put("args", args);
        }
        if (cwd != null) {
            params.put("cwd", cwd);
        }

        JsonNode result = client.send("background.start", params);
        return result.get("requestId").asText();
    }

    /**
     * Starts a background process with no arguments and default working directory.
     *
     * @param command the command to execute
     * @return the request ID assigned by the terminal host
     * @throws TerminalException if the request fails
     */
    public String start(String command) {
        return start(command, null, null);
    }
}
