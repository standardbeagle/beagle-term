package com.beagleterm.sdk;

import com.fasterxml.jackson.annotation.JsonProperty;

/**
 * Information about the current terminal session.
 *
 * @param sessionId        the unique session identifier
 * @param socketPath       the filesystem path of the Unix domain socket
 * @param connectedClients the number of currently connected clients
 */
public record SessionInfo(
        @JsonProperty("sessionId") String sessionId,
        @JsonProperty("socketPath") String socketPath,
        @JsonProperty("connectedClients") int connectedClients
) {}
