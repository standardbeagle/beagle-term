package com.beagleterm.sdk;

import com.fasterxml.jackson.databind.JsonNode;

/**
 * Exception wrapping a JSON-RPC 2.0 error from the BeagleTerm terminal host.
 *
 * <p>Contains the error code, message, and optional data from the server response.</p>
 */
public class TerminalException extends RuntimeException {

    private final int code;
    private final JsonNode data;

    /**
     * Creates a TerminalException from a JSON-RPC error.
     *
     * @param error the JSON-RPC error object
     */
    public TerminalException(JsonRpc.Error error) {
        super(formatMessage(error.code(), error.message()));
        this.code = error.code();
        this.data = error.data();
    }

    /**
     * Creates a TerminalException with a code and message.
     *
     * @param code    the JSON-RPC error code
     * @param message the error message
     */
    public TerminalException(int code, String message) {
        super(formatMessage(code, message));
        this.code = code;
        this.data = null;
    }

    /**
     * Creates a TerminalException wrapping another exception.
     *
     * @param message the error message
     * @param cause   the underlying cause
     */
    public TerminalException(String message, Throwable cause) {
        super(message, cause);
        this.code = JsonRpc.INTERNAL_ERROR;
        this.data = null;
    }

    /**
     * Returns the JSON-RPC error code.
     */
    public int code() {
        return code;
    }

    /**
     * Returns optional additional error data from the server, or null.
     */
    public JsonNode data() {
        return data;
    }

    /**
     * Returns true if this is an authentication-related error.
     */
    public boolean isAuthError() {
        return code == JsonRpc.AUTH_REQUIRED || code == JsonRpc.AUTH_FAILED;
    }

    private static String formatMessage(int code, String message) {
        return "JSON-RPC error %d: %s".formatted(code, message);
    }
}
