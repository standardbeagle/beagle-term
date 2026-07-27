/**
 * @file beagleterm.h
 * @brief BeagleTerm Terminal Socket Protocol - C SDK
 *
 * Client library for the BeagleTerm terminal socket protocol (JSON-RPC 2.0
 * over newline-delimited Unix domain sockets). Child processes use this SDK
 * to interact with the terminal host: display rich iframe content, start
 * background processes, and publish/subscribe to typed events.
 *
 * Protocol specification: see sdk/protocol/beagle-terminal.kdl
 *
 * Thread safety:
 *   - A single bt_client may be shared across threads.
 *   - Sends are serialized internally via mutex.
 *   - Notification dispatch runs on a dedicated reader thread.
 *   - Callback handlers are invoked on the reader thread; keep them fast.
 *
 * Memory ownership:
 *   - Functions that return allocated strings (char **out) transfer ownership
 *     to the caller. Free them with bt_free().
 *   - Strings passed to callbacks are valid only for the duration of the call.
 */

#ifndef BEAGLETERM_H
#define BEAGLETERM_H

#include <stddef.h>

#ifdef __cplusplus
extern "C" {
#endif

/* ── Version ─────────────────────────────────────────────────────────────── */

#define BEAGLETERM_VERSION_MAJOR 1
#define BEAGLETERM_VERSION_MINOR 0
#define BEAGLETERM_VERSION_PATCH 0
#define BEAGLETERM_VERSION_STRING "1.0.0"

/* ── Opaque client handle ────────────────────────────────────────────────── */

typedef struct bt_client bt_client;

/* ── Error codes ─────────────────────────────────────────────────────────── */

/**
 * Error codes returned by SDK functions.
 *
 * BT_OK indicates success. All negative values indicate failure.
 * Use bt_error_string() to get a human-readable description.
 */
typedef enum {
    BT_OK         =  0,   /**< Success */
    BT_ERR_CONNECT = -1,  /**< Failed to connect to socket */
    BT_ERR_AUTH    = -2,  /**< Authentication failed */
    BT_ERR_SEND    = -3,  /**< Failed to send message */
    BT_ERR_RECV    = -4,  /**< Failed to receive / read response */
    BT_ERR_TIMEOUT = -5,  /**< Response timed out */
    BT_ERR_PARSE   = -6,  /**< Failed to parse JSON response */
    BT_ERR_RPC     = -7,  /**< JSON-RPC error returned by server */
    BT_ERR_NOMEM   = -8,  /**< Memory allocation failed */
} bt_error;

/* ── JSON-RPC error codes (from protocol spec) ───────────────────────────── */

#define BT_RPC_PARSE_ERROR      (-32700)
#define BT_RPC_INVALID_REQUEST  (-32600)
#define BT_RPC_METHOD_NOT_FOUND (-32601)
#define BT_RPC_INVALID_PARAMS   (-32602)
#define BT_RPC_INTERNAL_ERROR   (-32603)
#define BT_RPC_AUTH_REQUIRED    (-32000)
#define BT_RPC_AUTH_FAILED      (-32001)

/* ── Callback types ──────────────────────────────────────────────────────── */

/**
 * Callback invoked when a subscribed event is delivered.
 *
 * @param topic      The event topic string (valid for duration of call).
 * @param data_json  The event payload as a JSON string, or NULL if no data.
 * @param userdata   User-provided context pointer from bt_event_subscribe().
 *
 * Called on the reader thread. Must return quickly; do not call bt_close()
 * from within this callback.
 */
typedef void (*bt_event_handler)(const char *topic, const char *data_json,
                                 void *userdata);

/**
 * Callback invoked when the iframe sends a postMessage to the host.
 *
 * @param data_json  The message payload as a JSON string.
 * @param userdata   User-provided context pointer from bt_iframe_on_message().
 *
 * Called on the reader thread. Must return quickly.
 */
typedef void (*bt_iframe_message_handler)(const char *data_json, void *userdata);

/* ── Connection ──────────────────────────────────────────────────────────── */

/**
 * Connects to the terminal socket using environment variables.
 *
 * Reads BEAGLE_TERMINAL_SOCKET for the socket path and
 * BEAGLE_TERMINAL_AUTH for the authentication key. Connects, authenticates,
 * and starts the background reader thread.
 *
 * @param[out] out  Receives the allocated client handle on success.
 * @return BT_OK on success, or a negative error code.
 */
bt_error bt_connect(bt_client **out);

/**
 * Connects to a specific socket path with an explicit auth key.
 *
 * @param[out] out         Receives the allocated client handle on success.
 * @param      socket_path Filesystem path to the Unix domain socket.
 * @param      auth_key    Authentication key string.
 * @return BT_OK on success, or a negative error code.
 */
bt_error bt_connect_to(bt_client **out, const char *socket_path,
                       const char *auth_key);

/**
 * Closes the connection and frees the client handle.
 *
 * Stops the reader thread, closes the socket, and releases all resources.
 * Safe to call with NULL. After this call, the pointer is invalid.
 *
 * @param client  The client handle, or NULL (no-op).
 */
void bt_close(bt_client *client);

/* ── Session ─────────────────────────────────────────────────────────────── */

/**
 * Queries session information from the terminal host.
 *
 * Any output parameter may be NULL if you do not need that value.
 * Returned strings must be freed with bt_free().
 *
 * @param      client            Active client handle.
 * @param[out] session_id        Receives the session ID string (caller frees).
 * @param[out] socket_path       Receives the socket path string (caller frees).
 * @param[out] connected_clients Receives the connected client count.
 * @return BT_OK on success, or a negative error code.
 */
bt_error bt_session_info(bt_client *client, char **session_id,
                         char **socket_path, int *connected_clients);

/* ── Iframe ──────────────────────────────────────────────────────────────── */

/**
 * Requests an iframe overlay displaying inline HTML (srcdoc mode).
 *
 * @param client   Active client handle.
 * @param content  HTML content string (required).
 * @param title    Optional title for the overlay (may be NULL).
 * @return BT_OK on success, or a negative error code.
 */
bt_error bt_iframe_request_srcdoc(bt_client *client, const char *content,
                                  const char *title);

/**
 * Requests an iframe overlay displaying a localhost URL (src mode).
 *
 * The URL must be a localhost HTTP(S) address (localhost, 127.0.0.1, or ::1).
 *
 * @param client  Active client handle.
 * @param url     Localhost URL (required).
 * @param title   Optional title for the overlay (may be NULL).
 * @return BT_OK on success, or a negative error code.
 */
bt_error bt_iframe_request_src(bt_client *client, const char *url,
                               const char *title);

/**
 * Releases (closes) the iframe overlay.
 *
 * @param client  Active client handle.
 * @return BT_OK on success, or a negative error code.
 */
bt_error bt_iframe_release(bt_client *client);

/**
 * Sends a postMessage to the iframe content.
 *
 * @param client     Active client handle.
 * @param data_json  JSON-encoded data to send (must be valid JSON).
 * @return BT_OK on success, or a negative error code.
 */
bt_error bt_iframe_post_message(bt_client *client, const char *data_json);

/**
 * Registers a callback for iframe postMessage notifications.
 *
 * Only one handler can be active at a time; calling again replaces the
 * previous handler. Pass NULL to unregister.
 *
 * @param client    Active client handle.
 * @param handler   Callback function, or NULL to unregister.
 * @param userdata  Opaque pointer passed to the callback.
 * @return BT_OK on success, or a negative error code.
 */
bt_error bt_iframe_on_message(bt_client *client,
                              bt_iframe_message_handler handler,
                              void *userdata);

/* ── Events ──────────────────────────────────────────────────────────────── */

/**
 * Publishes an event to all other subscribed clients.
 *
 * The publishing client does not receive its own event.
 *
 * @param client     Active client handle.
 * @param topic      Event topic string (required).
 * @param data_json  Optional JSON-encoded payload (may be NULL).
 * @return BT_OK on success, or a negative error code.
 */
bt_error bt_event_publish(bt_client *client, const char *topic,
                          const char *data_json);

/**
 * Subscribes to events on a topic.
 *
 * When events are published on this topic, the handler is invoked on the
 * reader thread. Only one handler per topic; re-subscribing replaces it.
 *
 * @param client    Active client handle.
 * @param topic     Event topic string (required).
 * @param handler   Callback function (required).
 * @param userdata  Opaque pointer passed to the callback.
 * @return BT_OK on success, or a negative error code.
 */
bt_error bt_event_subscribe(bt_client *client, const char *topic,
                            bt_event_handler handler, void *userdata);

/**
 * Unsubscribes from events on a topic.
 *
 * @param client  Active client handle.
 * @param topic   Event topic string (required).
 * @return BT_OK on success, or a negative error code.
 */
bt_error bt_event_unsubscribe(bt_client *client, const char *topic);

/* ── Background processes ────────────────────────────────────────────────── */

/**
 * Starts a background process managed by the terminal host.
 *
 * @param      client      Active client handle.
 * @param      command     Command to execute (required).
 * @param      args        Array of argument strings (may be NULL if nargs==0).
 * @param      nargs       Number of elements in args.
 * @param      cwd         Working directory (may be NULL for default).
 * @param[out] request_id  Receives the request ID string (caller frees with
 *                         bt_free()). May be NULL if not needed.
 * @return BT_OK on success, or a negative error code.
 */
bt_error bt_background_start(bt_client *client, const char *command,
                             const char **args, int nargs, const char *cwd,
                             char **request_id);

/* ── Memory management ───────────────────────────────────────────────────── */

/**
 * Frees memory allocated by the SDK (strings returned via char **out).
 *
 * Safe to call with NULL.
 *
 * @param ptr  Pointer to free, or NULL.
 */
void bt_free(void *ptr);

/**
 * Returns a human-readable description of an error code.
 *
 * The returned string is a static constant; do not free it.
 *
 * @param err  Error code.
 * @return Static string describing the error.
 */
const char *bt_error_string(bt_error err);

#ifdef __cplusplus
}
#endif

#endif /* BEAGLETERM_H */
