package com.beagleterm.sdk;

import com.fasterxml.jackson.annotation.JsonInclude;
import com.fasterxml.jackson.annotation.JsonProperty;
import com.fasterxml.jackson.databind.JsonNode;

/**
 * JSON-RPC 2.0 message types for the BeagleTerm Terminal Socket Protocol.
 *
 * <p>All messages use the JSON-RPC 2.0 wire format, serialized as newline-delimited JSON
 * over Unix domain sockets.</p>
 */
public final class JsonRpc {

    /** JSON-RPC 2.0 version string. */
    public static final String VERSION = "2.0";

    // Standard JSON-RPC 2.0 error codes
    public static final int PARSE_ERROR = -32700;
    public static final int INVALID_REQUEST = -32600;
    public static final int METHOD_NOT_FOUND = -32601;
    public static final int INVALID_PARAMS = -32602;
    public static final int INTERNAL_ERROR = -32603;

    // BeagleTerm custom error codes
    public static final int AUTH_REQUIRED = -32000;
    public static final int AUTH_FAILED = -32001;

    private JsonRpc() {
        // Utility class
    }

    /**
     * A JSON-RPC 2.0 request message.
     *
     * @param jsonrpc the protocol version, always "2.0"
     * @param method  the method name to invoke
     * @param params  the method parameters, may be null
     * @param id      the request identifier for correlating responses
     */
    @JsonInclude(JsonInclude.Include.NON_NULL)
    public record Request(
            @JsonProperty("jsonrpc") String jsonrpc,
            @JsonProperty("method") String method,
            @JsonProperty("params") Object params,
            @JsonProperty("id") long id
    ) {
        /**
         * Creates a request with the standard JSON-RPC 2.0 version.
         */
        public static Request of(String method, Object params, long id) {
            return new Request(VERSION, method, params, id);
        }
    }

    /**
     * A JSON-RPC 2.0 response message.
     *
     * @param jsonrpc the protocol version, always "2.0"
     * @param result  the result on success, null on error
     * @param error   the error on failure, null on success
     * @param id      the request identifier this response correlates to
     */
    @JsonInclude(JsonInclude.Include.NON_NULL)
    public record Response(
            @JsonProperty("jsonrpc") String jsonrpc,
            @JsonProperty("result") JsonNode result,
            @JsonProperty("error") Error error,
            @JsonProperty("id") long id
    ) {
        /** Returns true if this response indicates an error. */
        public boolean isError() {
            return error != null;
        }
    }

    /**
     * A JSON-RPC 2.0 notification (server to client, no ID, no response expected).
     *
     * @param jsonrpc the protocol version, always "2.0"
     * @param method  the notification method name
     * @param params  the notification parameters
     */
    @JsonInclude(JsonInclude.Include.NON_NULL)
    public record Notification(
            @JsonProperty("jsonrpc") String jsonrpc,
            @JsonProperty("method") String method,
            @JsonProperty("params") JsonNode params
    ) {}

    /**
     * A JSON-RPC 2.0 error object.
     *
     * @param code    the error code
     * @param message the error message
     * @param data    optional additional error data
     */
    @JsonInclude(JsonInclude.Include.NON_NULL)
    public record Error(
            @JsonProperty("code") int code,
            @JsonProperty("message") String message,
            @JsonProperty("data") JsonNode data
    ) {}

    /**
     * Raw wire message used for initial parsing to determine message type.
     * This is an internal class not intended for public use.
     */
    @JsonInclude(JsonInclude.Include.NON_NULL)
    record RawMessage(
            @JsonProperty("jsonrpc") String jsonrpc,
            @JsonProperty("id") Long id,
            @JsonProperty("method") String method,
            @JsonProperty("result") JsonNode result,
            @JsonProperty("error") Error error,
            @JsonProperty("params") JsonNode params
    ) {
        /** Returns true if this is a response (has ID and no method). */
        boolean isResponse() {
            return id != null && (method == null || method.isEmpty());
        }

        /** Returns true if this is a notification (has method and no ID). */
        boolean isNotification() {
            return method != null && !method.isEmpty() && id == null;
        }

        /** Converts to a Response record. */
        Response toResponse() {
            return new Response(jsonrpc, result, error, id);
        }

        /** Converts to a Notification record. */
        Notification toNotification() {
            return new Notification(jsonrpc, method, params);
        }
    }
}
