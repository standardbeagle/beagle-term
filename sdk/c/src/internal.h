/**
 * @file internal.h
 * @brief Shared internal types and declarations for the BeagleTerm C SDK.
 *
 * This header is private to the library; it is not installed or exposed.
 */

#ifndef BEAGLETERM_INTERNAL_H
#define BEAGLETERM_INTERNAL_H

#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>

/* ── JSON-RPC message types ──────────────────────────────────────────────── */

/**
 * Parsed JSON-RPC 2.0 response (success or error).
 *
 * If is_error is true, the error_code / error_message fields are valid.
 * Otherwise, result_json contains the serialized "result" value.
 * All strings are heap-allocated; free with free().
 */
typedef struct {
    int64_t  id;             /**< Request ID this response correlates to */
    bool     is_error;       /**< True if this is an error response */
    int      error_code;     /**< JSON-RPC error code (valid if is_error) */
    char    *error_message;  /**< Error message string (valid if is_error) */
    char    *result_json;    /**< Serialized result value (valid if !is_error) */
} jsonrpc_response;

/**
 * Parsed JSON-RPC 2.0 notification (server -> client).
 *
 * All strings are heap-allocated; free with jsonrpc_notification_free().
 */
typedef struct {
    char *method;      /**< Notification method name */
    char *params_json; /**< Serialized params object as JSON string */
} jsonrpc_notification;

/* ── JSON-RPC construction ───────────────────────────────────────────────── */

/**
 * Builds a JSON-RPC 2.0 request string.
 *
 * The returned string is heap-allocated and newline-terminated, ready to
 * write directly to the socket. Caller must free() the result.
 *
 * @param method      Method name string.
 * @param params_json JSON-encoded params object (without outer braces context),
 *                    or NULL for methods with no parameters. Must be a valid
 *                    JSON object string like {"key":"value"}.
 * @param id          Integer request ID.
 * @return Heap-allocated JSON string with trailing newline, or NULL on OOM.
 */
char *jsonrpc_build_request(const char *method, const char *params_json,
                            int64_t id);

/* ── JSON-RPC parsing ────────────────────────────────────────────────────── */

/**
 * Attempts to parse a line as a JSON-RPC 2.0 response.
 *
 * @param line  A single line of JSON (may or may not have trailing newline).
 * @param[out] resp  Filled on success. Caller must call jsonrpc_response_free().
 * @return true if the line was a valid response (has "id"), false otherwise.
 */
bool jsonrpc_parse_response(const char *line, jsonrpc_response *resp);

/**
 * Attempts to parse a line as a JSON-RPC 2.0 notification.
 *
 * @param line  A single line of JSON.
 * @param[out] notif  Filled on success. Caller must call jsonrpc_notification_free().
 * @return true if the line was a valid notification (has "method", no "id").
 */
bool jsonrpc_parse_notification(const char *line, jsonrpc_notification *notif);

/* ── Cleanup ─────────────────────────────────────────────────────────────── */

/**
 * Frees the internals of a parsed response (does not free the struct itself).
 */
void jsonrpc_response_free(jsonrpc_response *resp);

/**
 * Frees the internals of a parsed notification (does not free the struct itself).
 */
void jsonrpc_notification_free(jsonrpc_notification *notif);

/* ── JSON helpers (minimal builder) ──────────────────────────────────────── */

/**
 * Escapes a string for embedding in a JSON value (adds surrounding quotes).
 * Returns a heap-allocated string or NULL on OOM.
 */
char *json_escape_string(const char *str);

/**
 * Extracts a string value for a given key from a flat JSON object.
 * Returns a heap-allocated unescaped string, or NULL if the key is not
 * found or the value is not a string.
 */
char *json_get_string(const char *json, const char *key);

/**
 * Extracts an integer value for a given key from a flat JSON object.
 * Returns true and writes to *out on success, false on failure.
 */
bool json_get_int(const char *json, const char *key, int *out);

/**
 * Extracts the raw JSON value for a given key from a JSON object.
 * Returns a heap-allocated string containing the raw value, or NULL.
 */
char *json_get_value(const char *json, const char *key);

#endif /* BEAGLETERM_INTERNAL_H */
