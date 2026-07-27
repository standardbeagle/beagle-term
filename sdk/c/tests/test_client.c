/**
 * @file test_client.c
 * @brief Integration tests for the BeagleTerm C SDK client.
 *
 * Spins up a mock Unix domain socket server that speaks the BeagleTerm
 * terminal socket protocol (JSON-RPC 2.0 over newline-delimited JSON).
 * The mock server handles:
 *   - auth (validates key "test-key-123")
 *   - session.info
 *   - iframe.request / iframe.release / iframe.postMessage
 *   - event.publish / event.subscribe / event.unsubscribe
 *   - background.start
 *
 * It also sends notifications (event.delivery, iframe.message) to test
 * the client's callback dispatch.
 *
 * Each test creates a fresh socket + server thread, connects a client,
 * performs operations, and tears everything down.
 */

#define _POSIX_C_SOURCE 200809L
#define _DEFAULT_SOURCE

#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <stdbool.h>
#include <unistd.h>
#include <pthread.h>
#include <sys/socket.h>
#include <sys/un.h>
#include <stdatomic.h>
#include <errno.h>

#include "beagleterm/beagleterm.h"

/* We need the internal JSON helpers for the mock server */
#include "../src/internal.h"

/* ── Minimal test framework ──────────────────────────────────────────────── */

static int tests_run = 0;
static int tests_passed = 0;
static int tests_failed = 0;

#define TEST(name) \
    static void test_##name(void); \
    static void run_test_##name(void) { \
        tests_run++; \
        printf("  %-50s ", #name); \
        test_##name(); \
        tests_passed++; \
        printf("[PASS]\n"); \
    } \
    static void test_##name(void)

#define ASSERT(cond) \
    do { \
        if (!(cond)) { \
            printf("[FAIL]\n    Assertion failed: %s\n    at %s:%d\n", \
                   #cond, __FILE__, __LINE__); \
            tests_failed++; \
            tests_passed--; \
            return; \
        } \
    } while (0)

#define ASSERT_STR_EQ(a, b) \
    do { \
        const char *_a = (a); \
        const char *_b = (b); \
        if (!_a || !_b || strcmp(_a, _b) != 0) { \
            printf("[FAIL]\n    Expected: \"%s\"\n    Got:      \"%s\"\n" \
                   "    at %s:%d\n", \
                   _b ? _b : "(null)", _a ? _a : "(null)", \
                   __FILE__, __LINE__); \
            tests_failed++; \
            tests_passed--; \
            return; \
        } \
    } while (0)

#define ASSERT_INT_EQ(a, b) \
    do { \
        int _a = (a); \
        int _b = (b); \
        if (_a != _b) { \
            printf("[FAIL]\n    Expected: %d\n    Got:      %d\n" \
                   "    at %s:%d\n", _b, _a, __FILE__, __LINE__); \
            tests_failed++; \
            tests_passed--; \
            return; \
        } \
    } while (0)

/* ── Mock server ─────────────────────────────────────────────────────────── */

#define AUTH_KEY "test-key-123"
#define SOCKET_PATH_TEMPLATE "/tmp/beagle-test-XXXXXX"

typedef struct {
    char      socket_path[128];
    int       listen_fd;
    atomic_bool running;
    pthread_t thread;

    /* Flags set by mock server to track received requests */
    atomic_bool received_iframe_request;
    atomic_bool received_iframe_release;
    atomic_bool received_iframe_post_message;
    atomic_bool received_event_publish;
    atomic_bool received_background_start;

    /* Whether to send a notification after subscribe */
    atomic_bool send_event_notification;
    atomic_bool send_iframe_notification;
} mock_server;

/**
 * Reads a single newline-terminated line from a file descriptor.
 * Returns a heap-allocated string (without the newline), or NULL on EOF/error.
 */
static char *read_line(int fd)
{
    char buf[8192];
    size_t pos = 0;

    while (pos < sizeof(buf) - 1) {
        char c;
        ssize_t n = read(fd, &c, 1);
        if (n <= 0)
            return NULL;
        if (c == '\n') {
            buf[pos] = '\0';
            return strdup(buf);
        }
        buf[pos++] = c;
    }

    buf[pos] = '\0';
    return strdup(buf);
}

/**
 * Writes a line (with trailing newline) to a file descriptor.
 */
static bool write_line(int fd, const char *line)
{
    size_t len = strlen(line);
    /* Write the line */
    ssize_t n = write(fd, line, len);
    if (n != (ssize_t)len)
        return false;
    /* Write newline if not already there */
    if (len == 0 || line[len - 1] != '\n') {
        n = write(fd, "\n", 1);
        if (n != 1)
            return false;
    }
    return true;
}

/**
 * Builds a JSON-RPC success response string (no trailing newline).
 */
static char *build_response(int id, const char *result_json)
{
    char buf[4096];
    snprintf(buf, sizeof(buf),
             "{\"jsonrpc\":\"2.0\",\"id\":%d,\"result\":%s}",
             id, result_json);
    return strdup(buf);
}

/**
 * Builds a JSON-RPC error response string (no trailing newline).
 */
static char *build_error(int id, int code, const char *message)
{
    char buf[4096];
    char *esc_msg = json_escape_string(message);
    snprintf(buf, sizeof(buf),
             "{\"jsonrpc\":\"2.0\",\"id\":%d,"
             "\"error\":{\"code\":%d,\"message\":%s}}",
             id, code, esc_msg);
    free(esc_msg);
    return strdup(buf);
}

/**
 * Mock server handler for a single client connection.
 */
static void handle_mock_client(mock_server *srv, int client_fd)
{
    bool authenticated = false;

    while (atomic_load(&srv->running)) {
        char *line = read_line(client_fd);
        if (!line)
            break;

        /* Parse as a JSON-RPC request */
        int id = 0;
        json_get_int(line, "id", &id);
        char *method = json_get_string(line, "method");
        char *params_raw = json_get_value(line, "params");

        if (!method) {
            free(line);
            free(params_raw);
            continue;
        }

        /* Require auth first */
        if (!authenticated && strcmp(method, "auth") != 0) {
            char *err = build_error(id, -32000, "Authentication required");
            write_line(client_fd, err);
            free(err);
            free(method);
            free(params_raw);
            free(line);
            continue;
        }

        if (strcmp(method, "auth") == 0) {
            char *key = params_raw ? json_get_string(params_raw, "key") : NULL;
            if (key && strcmp(key, AUTH_KEY) == 0) {
                authenticated = true;
                char *resp = build_response(id, "{\"authenticated\":true}");
                write_line(client_fd, resp);
                free(resp);
            } else {
                char *err = build_error(id, -32001, "Authentication failed");
                write_line(client_fd, err);
                free(err);
            }
            free(key);

        } else if (strcmp(method, "session.info") == 0) {
            char buf[512];
            char *esc_path = json_escape_string(srv->socket_path);
            snprintf(buf, sizeof(buf),
                     "{\"sessionId\":\"test-session-001\","
                     "\"socketPath\":%s,"
                     "\"connectedClients\":1}", esc_path);
            free(esc_path);
            char *resp = build_response(id, buf);
            write_line(client_fd, resp);
            free(resp);

        } else if (strcmp(method, "iframe.request") == 0) {
            atomic_store(&srv->received_iframe_request, true);
            char *resp = build_response(id, "{\"requested\":true}");
            write_line(client_fd, resp);
            free(resp);

        } else if (strcmp(method, "iframe.release") == 0) {
            atomic_store(&srv->received_iframe_release, true);
            char *resp = build_response(id, "{\"released\":true}");
            write_line(client_fd, resp);
            free(resp);

        } else if (strcmp(method, "iframe.postMessage") == 0) {
            atomic_store(&srv->received_iframe_post_message, true);
            char *resp = build_response(id, "{\"sent\":true}");
            write_line(client_fd, resp);
            free(resp);

            /* Optionally send an iframe.message notification back */
            if (atomic_load(&srv->send_iframe_notification)) {
                const char *notif =
                    "{\"jsonrpc\":\"2.0\",\"method\":\"iframe.message\","
                    "\"params\":{\"data\":{\"type\":\"reply\",\"ok\":true}}}";
                write_line(client_fd, notif);
                atomic_store(&srv->send_iframe_notification, false);
            }

        } else if (strcmp(method, "event.publish") == 0) {
            atomic_store(&srv->received_event_publish, true);
            char *resp = build_response(id, "{\"published\":true}");
            write_line(client_fd, resp);
            free(resp);

        } else if (strcmp(method, "event.subscribe") == 0) {
            char *topic = params_raw ? json_get_string(params_raw, "topic") : NULL;
            if (topic) {
                char buf[256];
                char *esc = json_escape_string(topic);
                snprintf(buf, sizeof(buf), "{\"subscribed\":%s}", esc);
                free(esc);
                char *resp = build_response(id, buf);
                write_line(client_fd, resp);
                free(resp);

                /* Send a notification if requested */
                if (atomic_load(&srv->send_event_notification)) {
                    usleep(10000); /* 10ms delay to ensure client is ready */
                    char notif[512];
                    char *esc_topic = json_escape_string(topic);
                    snprintf(notif, sizeof(notif),
                             "{\"jsonrpc\":\"2.0\",\"method\":\"event.delivery\","
                             "\"params\":{\"topic\":%s,"
                             "\"data\":{\"value\":42}}}", esc_topic);
                    free(esc_topic);
                    write_line(client_fd, notif);
                    atomic_store(&srv->send_event_notification, false);
                }

                free(topic);
            }

        } else if (strcmp(method, "event.unsubscribe") == 0) {
            char *topic = params_raw ? json_get_string(params_raw, "topic") : NULL;
            if (topic) {
                char buf[256];
                char *esc = json_escape_string(topic);
                snprintf(buf, sizeof(buf), "{\"unsubscribed\":%s}", esc);
                free(esc);
                char *resp = build_response(id, buf);
                write_line(client_fd, resp);
                free(resp);
                free(topic);
            }

        } else if (strcmp(method, "background.start") == 0) {
            atomic_store(&srv->received_background_start, true);
            char *resp = build_response(id,
                "{\"requestId\":\"req-abc-123\"}");
            write_line(client_fd, resp);
            free(resp);

        } else {
            char *err = build_error(id, -32601, "Method not found");
            write_line(client_fd, err);
            free(err);
        }

        free(method);
        free(params_raw);
        free(line);
    }

    close(client_fd);
}

static void *mock_server_thread(void *arg)
{
    mock_server *srv = (mock_server *)arg;

    while (atomic_load(&srv->running)) {
        struct sockaddr_un client_addr;
        socklen_t client_len = sizeof(client_addr);

        int client_fd = accept(srv->listen_fd,
                               (struct sockaddr *)&client_addr, &client_len);
        if (client_fd < 0) {
            if (errno == EINVAL || errno == EBADF)
                break; /* socket closed */
            continue;
        }

        handle_mock_client(srv, client_fd);
    }

    return NULL;
}

static bool mock_server_start(mock_server *srv)
{
    memset(srv, 0, sizeof(*srv));
    atomic_store(&srv->running, true);
    atomic_store(&srv->received_iframe_request, false);
    atomic_store(&srv->received_iframe_release, false);
    atomic_store(&srv->received_iframe_post_message, false);
    atomic_store(&srv->received_event_publish, false);
    atomic_store(&srv->received_background_start, false);
    atomic_store(&srv->send_event_notification, false);
    atomic_store(&srv->send_iframe_notification, false);

    /* Create a unique socket path */
    char tmp[] = SOCKET_PATH_TEMPLATE;
    int tmpfd = mkstemp(tmp);
    if (tmpfd < 0)
        return false;
    close(tmpfd);
    unlink(tmp); /* Remove the temp file; we will use the path for a socket */
    snprintf(srv->socket_path, sizeof(srv->socket_path), "%s.sock", tmp);

    /* Create listening socket */
    srv->listen_fd = socket(AF_UNIX, SOCK_STREAM, 0);
    if (srv->listen_fd < 0)
        return false;

    struct sockaddr_un addr;
    memset(&addr, 0, sizeof(addr));
    addr.sun_family = AF_UNIX;
    strncpy(addr.sun_path, srv->socket_path, sizeof(addr.sun_path) - 1);

    if (bind(srv->listen_fd, (struct sockaddr *)&addr, sizeof(addr)) < 0) {
        close(srv->listen_fd);
        return false;
    }

    if (listen(srv->listen_fd, 5) < 0) {
        close(srv->listen_fd);
        unlink(srv->socket_path);
        return false;
    }

    if (pthread_create(&srv->thread, NULL, mock_server_thread, srv) != 0) {
        close(srv->listen_fd);
        unlink(srv->socket_path);
        return false;
    }

    /* Small delay to ensure the server is ready to accept */
    usleep(20000);
    return true;
}

static void mock_server_stop(mock_server *srv)
{
    atomic_store(&srv->running, false);

    /* Unblock the accept() call by connecting and immediately closing.
       close() alone does not reliably unblock accept() on Linux. */
    int wake_fd = socket(AF_UNIX, SOCK_STREAM, 0);
    if (wake_fd >= 0) {
        struct sockaddr_un addr;
        memset(&addr, 0, sizeof(addr));
        addr.sun_family = AF_UNIX;
        strncpy(addr.sun_path, srv->socket_path, sizeof(addr.sun_path) - 1);
        connect(wake_fd, (struct sockaddr *)&addr, sizeof(addr));
        close(wake_fd);
    }

    close(srv->listen_fd);
    pthread_join(srv->thread, NULL);
    unlink(srv->socket_path);
}

/* ── Tests ───────────────────────────────────────────────────────────────── */

TEST(connect_and_auth)
{
    mock_server srv;
    ASSERT(mock_server_start(&srv));

    bt_client *client = NULL;
    bt_error err = bt_connect_to(&client, srv.socket_path, AUTH_KEY);
    ASSERT_INT_EQ(err, BT_OK);
    ASSERT(client != NULL);

    bt_close(client);
    mock_server_stop(&srv);
}

TEST(connect_bad_auth)
{
    mock_server srv;
    ASSERT(mock_server_start(&srv));

    bt_client *client = NULL;
    bt_error err = bt_connect_to(&client, srv.socket_path, "wrong-key");
    ASSERT_INT_EQ(err, BT_ERR_AUTH);
    ASSERT(client == NULL);

    mock_server_stop(&srv);
}

TEST(connect_bad_socket)
{
    bt_client *client = NULL;
    bt_error err = bt_connect_to(&client, "/tmp/nonexistent.sock", AUTH_KEY);
    ASSERT_INT_EQ(err, BT_ERR_CONNECT);
    ASSERT(client == NULL);
}

TEST(connect_null_params)
{
    bt_error err = bt_connect_to(NULL, "/tmp/x.sock", AUTH_KEY);
    ASSERT_INT_EQ(err, BT_ERR_CONNECT);

    bt_client *client = NULL;
    err = bt_connect_to(&client, NULL, AUTH_KEY);
    ASSERT_INT_EQ(err, BT_ERR_CONNECT);

    err = bt_connect_to(&client, "/tmp/x.sock", NULL);
    ASSERT_INT_EQ(err, BT_ERR_CONNECT);
}

TEST(session_info)
{
    mock_server srv;
    ASSERT(mock_server_start(&srv));

    bt_client *client = NULL;
    bt_error err = bt_connect_to(&client, srv.socket_path, AUTH_KEY);
    ASSERT_INT_EQ(err, BT_OK);

    char *session_id = NULL;
    char *socket_path = NULL;
    int connected_clients = 0;

    err = bt_session_info(client, &session_id, &socket_path, &connected_clients);
    ASSERT_INT_EQ(err, BT_OK);
    ASSERT_STR_EQ(session_id, "test-session-001");
    ASSERT_STR_EQ(socket_path, srv.socket_path);
    ASSERT_INT_EQ(connected_clients, 1);

    bt_free(session_id);
    bt_free(socket_path);
    bt_close(client);
    mock_server_stop(&srv);
}

TEST(session_info_partial_output)
{
    /* Can request only some fields by passing NULL for others */
    mock_server srv;
    ASSERT(mock_server_start(&srv));

    bt_client *client = NULL;
    bt_error err = bt_connect_to(&client, srv.socket_path, AUTH_KEY);
    ASSERT_INT_EQ(err, BT_OK);

    int connected_clients = 0;
    err = bt_session_info(client, NULL, NULL, &connected_clients);
    ASSERT_INT_EQ(err, BT_OK);
    ASSERT_INT_EQ(connected_clients, 1);

    bt_close(client);
    mock_server_stop(&srv);
}

TEST(iframe_request_srcdoc)
{
    mock_server srv;
    ASSERT(mock_server_start(&srv));

    bt_client *client = NULL;
    ASSERT_INT_EQ(bt_connect_to(&client, srv.socket_path, AUTH_KEY), BT_OK);

    bt_error err = bt_iframe_request_srcdoc(client,
        "<h1>Hello</h1>", "Test Title");
    ASSERT_INT_EQ(err, BT_OK);
    ASSERT(atomic_load(&srv.received_iframe_request));

    bt_close(client);
    mock_server_stop(&srv);
}

TEST(iframe_request_src)
{
    mock_server srv;
    ASSERT(mock_server_start(&srv));

    bt_client *client = NULL;
    ASSERT_INT_EQ(bt_connect_to(&client, srv.socket_path, AUTH_KEY), BT_OK);

    bt_error err = bt_iframe_request_src(client,
        "http://localhost:3000", NULL);
    ASSERT_INT_EQ(err, BT_OK);
    ASSERT(atomic_load(&srv.received_iframe_request));

    bt_close(client);
    mock_server_stop(&srv);
}

TEST(iframe_release)
{
    mock_server srv;
    ASSERT(mock_server_start(&srv));

    bt_client *client = NULL;
    ASSERT_INT_EQ(bt_connect_to(&client, srv.socket_path, AUTH_KEY), BT_OK);

    bt_error err = bt_iframe_release(client);
    ASSERT_INT_EQ(err, BT_OK);
    ASSERT(atomic_load(&srv.received_iframe_release));

    bt_close(client);
    mock_server_stop(&srv);
}

TEST(iframe_post_message)
{
    mock_server srv;
    ASSERT(mock_server_start(&srv));

    bt_client *client = NULL;
    ASSERT_INT_EQ(bt_connect_to(&client, srv.socket_path, AUTH_KEY), BT_OK);

    bt_error err = bt_iframe_post_message(client, "{\"action\":\"click\"}");
    ASSERT_INT_EQ(err, BT_OK);
    ASSERT(atomic_load(&srv.received_iframe_post_message));

    bt_close(client);
    mock_server_stop(&srv);
}

/* Shared state for notification callback tests */
static atomic_bool event_received;
static char event_topic_buf[256];
static char event_data_buf[1024];

static void test_event_handler(const char *topic, const char *data_json,
                               void *userdata)
{
    (void)userdata;
    if (topic)
        strncpy(event_topic_buf, topic, sizeof(event_topic_buf) - 1);
    if (data_json)
        strncpy(event_data_buf, data_json, sizeof(event_data_buf) - 1);
    atomic_store(&event_received, true);
}

TEST(event_subscribe_and_receive)
{
    mock_server srv;
    ASSERT(mock_server_start(&srv));
    atomic_store(&srv.send_event_notification, true);

    bt_client *client = NULL;
    ASSERT_INT_EQ(bt_connect_to(&client, srv.socket_path, AUTH_KEY), BT_OK);

    atomic_store(&event_received, false);
    memset(event_topic_buf, 0, sizeof(event_topic_buf));
    memset(event_data_buf, 0, sizeof(event_data_buf));

    bt_error err = bt_event_subscribe(client, "build.done",
                                      test_event_handler, NULL);
    ASSERT_INT_EQ(err, BT_OK);

    /* Wait a bit for the notification to arrive */
    for (int i = 0; i < 100 && !atomic_load(&event_received); i++)
        usleep(10000);

    ASSERT(atomic_load(&event_received));
    ASSERT_STR_EQ(event_topic_buf, "build.done");
    /* The data should contain the value 42 */
    ASSERT(strstr(event_data_buf, "42") != NULL);

    bt_close(client);
    mock_server_stop(&srv);
}

TEST(event_publish)
{
    mock_server srv;
    ASSERT(mock_server_start(&srv));

    bt_client *client = NULL;
    ASSERT_INT_EQ(bt_connect_to(&client, srv.socket_path, AUTH_KEY), BT_OK);

    bt_error err = bt_event_publish(client, "status.update",
                                    "{\"status\":\"running\"}");
    ASSERT_INT_EQ(err, BT_OK);
    ASSERT(atomic_load(&srv.received_event_publish));

    bt_close(client);
    mock_server_stop(&srv);
}

TEST(event_publish_no_data)
{
    mock_server srv;
    ASSERT(mock_server_start(&srv));

    bt_client *client = NULL;
    ASSERT_INT_EQ(bt_connect_to(&client, srv.socket_path, AUTH_KEY), BT_OK);

    bt_error err = bt_event_publish(client, "ping", NULL);
    ASSERT_INT_EQ(err, BT_OK);

    bt_close(client);
    mock_server_stop(&srv);
}

TEST(event_unsubscribe)
{
    mock_server srv;
    ASSERT(mock_server_start(&srv));

    bt_client *client = NULL;
    ASSERT_INT_EQ(bt_connect_to(&client, srv.socket_path, AUTH_KEY), BT_OK);

    /* Subscribe first, then unsubscribe */
    bt_error err = bt_event_subscribe(client, "temp.topic",
                                      test_event_handler, NULL);
    ASSERT_INT_EQ(err, BT_OK);

    err = bt_event_unsubscribe(client, "temp.topic");
    ASSERT_INT_EQ(err, BT_OK);

    bt_close(client);
    mock_server_stop(&srv);
}

TEST(background_start)
{
    mock_server srv;
    ASSERT(mock_server_start(&srv));

    bt_client *client = NULL;
    ASSERT_INT_EQ(bt_connect_to(&client, srv.socket_path, AUTH_KEY), BT_OK);

    const char *args[] = {"--verbose", "--output", "/tmp/out.log"};
    char *request_id = NULL;

    bt_error err = bt_background_start(client, "build.sh", args, 3,
                                       "/home/user/project", &request_id);
    ASSERT_INT_EQ(err, BT_OK);
    ASSERT(atomic_load(&srv.received_background_start));
    ASSERT(request_id != NULL);
    ASSERT_STR_EQ(request_id, "req-abc-123");

    bt_free(request_id);
    bt_close(client);
    mock_server_stop(&srv);
}

TEST(background_start_no_args)
{
    mock_server srv;
    ASSERT(mock_server_start(&srv));

    bt_client *client = NULL;
    ASSERT_INT_EQ(bt_connect_to(&client, srv.socket_path, AUTH_KEY), BT_OK);

    bt_error err = bt_background_start(client, "cleanup.sh",
                                       NULL, 0, NULL, NULL);
    ASSERT_INT_EQ(err, BT_OK);

    bt_close(client);
    mock_server_stop(&srv);
}

static atomic_bool iframe_msg_received;
static char iframe_msg_buf[1024];

static void test_iframe_handler(const char *data_json, void *userdata)
{
    (void)userdata;
    if (data_json)
        strncpy(iframe_msg_buf, data_json, sizeof(iframe_msg_buf) - 1);
    atomic_store(&iframe_msg_received, true);
}

TEST(iframe_message_notification)
{
    mock_server srv;
    ASSERT(mock_server_start(&srv));
    atomic_store(&srv.send_iframe_notification, true);

    bt_client *client = NULL;
    ASSERT_INT_EQ(bt_connect_to(&client, srv.socket_path, AUTH_KEY), BT_OK);

    atomic_store(&iframe_msg_received, false);
    memset(iframe_msg_buf, 0, sizeof(iframe_msg_buf));

    bt_error err = bt_iframe_on_message(client, test_iframe_handler, NULL);
    ASSERT_INT_EQ(err, BT_OK);

    /* Send a postMessage which triggers the mock to reply with a notification */
    err = bt_iframe_post_message(client, "{\"ping\":true}");
    ASSERT_INT_EQ(err, BT_OK);

    /* Wait for the notification */
    for (int i = 0; i < 100 && !atomic_load(&iframe_msg_received); i++)
        usleep(10000);

    ASSERT(atomic_load(&iframe_msg_received));
    ASSERT(strstr(iframe_msg_buf, "reply") != NULL);

    bt_close(client);
    mock_server_stop(&srv);
}

TEST(error_string_coverage)
{
    ASSERT_STR_EQ(bt_error_string(BT_OK), "Success");
    ASSERT_STR_EQ(bt_error_string(BT_ERR_CONNECT),
                  "Failed to connect to terminal socket");
    ASSERT_STR_EQ(bt_error_string(BT_ERR_AUTH),
                  "Authentication failed");
    ASSERT_STR_EQ(bt_error_string(BT_ERR_SEND),
                  "Failed to send message");
    ASSERT_STR_EQ(bt_error_string(BT_ERR_RECV),
                  "Failed to receive response");
    ASSERT_STR_EQ(bt_error_string(BT_ERR_TIMEOUT),
                  "Response timed out");
    ASSERT_STR_EQ(bt_error_string(BT_ERR_PARSE),
                  "Failed to parse JSON response");
    ASSERT_STR_EQ(bt_error_string(BT_ERR_RPC),
                  "JSON-RPC error returned by server");
    ASSERT_STR_EQ(bt_error_string(BT_ERR_NOMEM),
                  "Memory allocation failed");
    /* Unknown error code */
    ASSERT_STR_EQ(bt_error_string((bt_error)-999), "Unknown error");
}

TEST(bt_close_null_is_safe)
{
    /* Should not crash */
    bt_close(NULL);
}

TEST(bt_free_null_is_safe)
{
    /* Should not crash */
    bt_free(NULL);
}

/* ── Main ────────────────────────────────────────────────────────────────── */

int main(void)
{
    printf("test_client:\n");

    /* Connection tests */
    run_test_connect_and_auth();
    run_test_connect_bad_auth();
    run_test_connect_bad_socket();
    run_test_connect_null_params();

    /* Session tests */
    run_test_session_info();
    run_test_session_info_partial_output();

    /* Iframe tests */
    run_test_iframe_request_srcdoc();
    run_test_iframe_request_src();
    run_test_iframe_release();
    run_test_iframe_post_message();
    run_test_iframe_message_notification();

    /* Event tests */
    run_test_event_subscribe_and_receive();
    run_test_event_publish();
    run_test_event_publish_no_data();
    run_test_event_unsubscribe();

    /* Background tests */
    run_test_background_start();
    run_test_background_start_no_args();

    /* Utility tests */
    run_test_error_string_coverage();
    run_test_bt_close_null_is_safe();
    run_test_bt_free_null_is_safe();

    printf("\n  %d tests run, %d passed, %d failed\n\n",
           tests_run, tests_passed, tests_failed);

    return tests_failed > 0 ? 1 : 0;
}
