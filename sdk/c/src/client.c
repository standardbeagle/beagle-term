/**
 * @file client.c
 * @brief BeagleTerm Terminal Socket Protocol client implementation.
 *
 * Architecture:
 *   - Socket connection via AF_UNIX + SOCK_STREAM (Linux/macOS).
 *     Windows AF_UNIX support requires Windows 10 1803+ (build 17134).
 *   - Background pthread reads newline-delimited JSON from the socket.
 *   - Incoming messages are classified as responses (have "id") or
 *     notifications (have "method", no "id").
 *   - Responses are matched to pending requests via integer ID and delivered
 *     through a per-request condition variable.
 *   - Notifications (event.delivery, iframe.message) are dispatched to
 *     registered callbacks directly on the reader thread.
 *   - Sends are serialized by a mutex (single writer at a time).
 */

/* Expose POSIX APIs (clock_gettime, strdup, etc.) on strict C11 builds */
#ifndef _WIN32
    #define _POSIX_C_SOURCE 200809L
#endif

#include "beagleterm/beagleterm.h"
#include "internal.h"
#include "strbuf.h"

#include <errno.h>
#include <stdatomic.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

/* ── Platform headers ────────────────────────────────────────────────────── */

#ifdef _WIN32
    #include <winsock2.h>
    #include <afunix.h>
    #include <windows.h>
    #include <process.h>
    typedef SOCKET socket_t;
    #define INVALID_SOCK INVALID_SOCKET
    #define CLOSESOCKET closesocket
#else
    #include <pthread.h>
    #include <sys/socket.h>
    #include <sys/un.h>
    #include <unistd.h>
    typedef int socket_t;
    #define INVALID_SOCK (-1)
    #define CLOSESOCKET close
#endif

/* ── Compile-time checks ─────────────────────────────────────────────────── */

_Static_assert(sizeof(int) >= 4, "int must be at least 32 bits");
_Static_assert(BT_OK == 0, "BT_OK must be zero for boolean idioms");

/* ── Constants ───────────────────────────────────────────────────────────── */

#define MAX_PENDING_REQUESTS 64    /**< Max in-flight requests */
#define READ_BUF_INITIAL     4096  /**< Initial recv buffer size */
#define MAX_EVENT_SUBS       128   /**< Max event subscriptions */
#define DEFAULT_TIMEOUT_SEC  30    /**< Response wait timeout */

/* ── Pending request slot ────────────────────────────────────────────────── */

/**
 * A slot representing one in-flight request awaiting a response.
 * The reader thread fills in the response and signals the condition variable;
 * the calling thread waits on it.
 */
typedef struct {
    int64_t          id;       /**< Request ID, or 0 if slot is free */
    bool             ready;    /**< True when response has been filled in */
    jsonrpc_response response; /**< Filled by reader thread */
#ifdef _WIN32
    CRITICAL_SECTION   cs;
    CONDITION_VARIABLE cv;
#else
    pthread_mutex_t  mtx;
    pthread_cond_t   cond;
#endif
} pending_request;

/* ── Event subscription ──────────────────────────────────────────────────── */

typedef struct {
    char            *topic;
    bt_event_handler handler;
    void            *userdata;
} event_sub;

/* ── Client structure ────────────────────────────────────────────────────── */

struct bt_client {
    socket_t            sock;
    atomic_bool         running;

#ifdef _WIN32
    HANDLE              reader_thread;
    CRITICAL_SECTION    write_cs;
    CRITICAL_SECTION    subs_cs;
#else
    pthread_t           reader_thread;
    pthread_mutex_t     write_mtx;
    pthread_mutex_t     subs_mtx;
#endif

    atomic_int_fast64_t next_id;

    pending_request     pending[MAX_PENDING_REQUESTS];

    event_sub           subs[MAX_EVENT_SUBS];
    int                 nsubs;

    bt_iframe_message_handler iframe_handler;
    void                     *iframe_userdata;

    char   *recv_buf;
    size_t  recv_len;
    size_t  recv_cap;
};

/* ── Forward declarations ────────────────────────────────────────────────── */

static bt_error client_send_raw(bt_client *c, const char *data, size_t len);
static bt_error client_rpc(bt_client *c, const char *method,
                           const char *params_json, jsonrpc_response *resp);
static bt_error client_rpc_simple(bt_client *c, const char *method,
                                  const char *params_json);
static void     dispatch_notification(bt_client *c, jsonrpc_notification *n);
static void     dispatch_response(bt_client *c, jsonrpc_response *resp);
static void     process_line(bt_client *c, const char *line);

#ifdef _WIN32
static unsigned __stdcall reader_thread_func(void *arg);
#else
static void *reader_thread_func(void *arg);
#endif

/* ── Pending request management ──────────────────────────────────────────── */

static void pending_init(pending_request *pr)
{
    memset(pr, 0, sizeof(*pr));
#ifdef _WIN32
    InitializeCriticalSection(&pr->cs);
    InitializeConditionVariable(&pr->cv);
#else
    pthread_mutex_init(&pr->mtx, NULL);
    pthread_cond_init(&pr->cond, NULL);
#endif
}

static void pending_destroy(pending_request *pr)
{
#ifdef _WIN32
    DeleteCriticalSection(&pr->cs);
#else
    pthread_mutex_destroy(&pr->mtx);
    pthread_cond_destroy(&pr->cond);
#endif
    jsonrpc_response_free(&pr->response);
}

/**
 * Allocates a pending request slot and returns its ID.
 * Returns 0 if no slot is available.
 */
static int64_t pending_alloc(bt_client *c)
{
    int64_t id = atomic_fetch_add(&c->next_id, 1) + 1;

    for (int i = 0; i < MAX_PENDING_REQUESTS; i++) {
        pending_request *pr = &c->pending[i];
#ifdef _WIN32
        EnterCriticalSection(&pr->cs);
        if (pr->id == 0) {
            pr->id = id;
            pr->ready = false;
            memset(&pr->response, 0, sizeof(pr->response));
            LeaveCriticalSection(&pr->cs);
            return id;
        }
        LeaveCriticalSection(&pr->cs);
#else
        pthread_mutex_lock(&pr->mtx);
        if (pr->id == 0) {
            pr->id = id;
            pr->ready = false;
            memset(&pr->response, 0, sizeof(pr->response));
            pthread_mutex_unlock(&pr->mtx);
            return id;
        }
        pthread_mutex_unlock(&pr->mtx);
#endif
    }

    return 0;
}

/**
 * Waits for a pending request to complete.
 * On return, resp is filled and the slot is freed.
 */
static bt_error pending_wait(bt_client *c, int64_t id, jsonrpc_response *resp)
{
    for (int i = 0; i < MAX_PENDING_REQUESTS; i++) {
        pending_request *pr = &c->pending[i];

#ifdef _WIN32
        EnterCriticalSection(&pr->cs);
        if (pr->id != id) {
            LeaveCriticalSection(&pr->cs);
            continue;
        }
        while (!pr->ready && atomic_load(&c->running)) {
            if (!SleepConditionVariableCS(&pr->cv, &pr->cs,
                                          DEFAULT_TIMEOUT_SEC * 1000)) {
                if (GetLastError() == ERROR_TIMEOUT) {
                    pr->id = 0;
                    LeaveCriticalSection(&pr->cs);
                    return BT_ERR_TIMEOUT;
                }
            }
        }
        if (!pr->ready) {
            pr->id = 0;
            LeaveCriticalSection(&pr->cs);
            return BT_ERR_RECV;
        }
        *resp = pr->response;
        memset(&pr->response, 0, sizeof(pr->response));
        pr->id = 0;
        LeaveCriticalSection(&pr->cs);
        return BT_OK;
#else
        pthread_mutex_lock(&pr->mtx);
        if (pr->id != id) {
            pthread_mutex_unlock(&pr->mtx);
            continue;
        }

        struct timespec ts;
        clock_gettime(CLOCK_REALTIME, &ts);
        ts.tv_sec += DEFAULT_TIMEOUT_SEC;

        while (!pr->ready && atomic_load(&c->running)) {
            int rc = pthread_cond_timedwait(&pr->cond, &pr->mtx, &ts);
            if (rc == ETIMEDOUT) {
                pr->id = 0;
                pthread_mutex_unlock(&pr->mtx);
                return BT_ERR_TIMEOUT;
            }
        }

        if (!pr->ready) {
            pr->id = 0;
            pthread_mutex_unlock(&pr->mtx);
            return BT_ERR_RECV;
        }

        *resp = pr->response;
        memset(&pr->response, 0, sizeof(pr->response));
        pr->id = 0;
        pthread_mutex_unlock(&pr->mtx);
        return BT_OK;
#endif
    }

    return BT_ERR_RECV;
}

/* ── Socket I/O ──────────────────────────────────────────────────────────── */

static bt_error client_send_raw(bt_client *c, const char *data, size_t len)
{
    if (!atomic_load(&c->running))
        return BT_ERR_SEND;

#ifdef _WIN32
    EnterCriticalSection(&c->write_cs);
#else
    pthread_mutex_lock(&c->write_mtx);
#endif

    size_t total = 0;
    bt_error err = BT_OK;

    while (total < len) {
#ifdef _WIN32
        int n = send(c->sock, data + total, (int)(len - total), 0);
        if (n == SOCKET_ERROR) {
            err = BT_ERR_SEND;
            break;
        }
#else
        ssize_t n = send(c->sock, data + total, len - total, MSG_NOSIGNAL);
        if (n <= 0) {
            err = BT_ERR_SEND;
            break;
        }
#endif
        total += (size_t)n;
    }

#ifdef _WIN32
    LeaveCriticalSection(&c->write_cs);
#else
    pthread_mutex_unlock(&c->write_mtx);
#endif
    return err;
}

/* ── Reader thread ───────────────────────────────────────────────────────── */

static void process_line(bt_client *c, const char *line)
{
    /* Try parsing as a response first (has "id" field) */
    jsonrpc_response resp;
    if (jsonrpc_parse_response(line, &resp)) {
        dispatch_response(c, &resp);
        return;
    }

    /* Try parsing as a notification (has "method", no "id") */
    jsonrpc_notification notif;
    if (jsonrpc_parse_notification(line, &notif)) {
        dispatch_notification(c, &notif);
        jsonrpc_notification_free(&notif);
        return;
    }

    /* Unknown message format — silently drop */
}

static void dispatch_response(bt_client *c, jsonrpc_response *resp)
{
    for (int i = 0; i < MAX_PENDING_REQUESTS; i++) {
        pending_request *pr = &c->pending[i];

#ifdef _WIN32
        EnterCriticalSection(&pr->cs);
        if (pr->id == resp->id && !pr->ready) {
            pr->response = *resp;
            pr->ready = true;
            WakeConditionVariable(&pr->cv);
            LeaveCriticalSection(&pr->cs);
            return;
        }
        LeaveCriticalSection(&pr->cs);
#else
        pthread_mutex_lock(&pr->mtx);
        if (pr->id == resp->id && !pr->ready) {
            pr->response = *resp;
            pr->ready = true;
            pthread_cond_signal(&pr->cond);
            pthread_mutex_unlock(&pr->mtx);
            return;
        }
        pthread_mutex_unlock(&pr->mtx);
#endif
    }

    /* No matching pending request — discard */
    jsonrpc_response_free(resp);
}

static void dispatch_notification(bt_client *c, jsonrpc_notification *n)
{
    if (!n->method)
        return;

    if (strcmp(n->method, "event.delivery") == 0 && n->params_json) {
        char *topic = json_get_string(n->params_json, "topic");
        if (!topic)
            return;

        char *data = json_get_value(n->params_json, "data");

        /* Find matching subscription under lock */
        bt_event_handler handler = NULL;
        void *userdata = NULL;

#ifdef _WIN32
        EnterCriticalSection(&c->subs_cs);
#else
        pthread_mutex_lock(&c->subs_mtx);
#endif
        for (int i = 0; i < c->nsubs; i++) {
            if (c->subs[i].topic && strcmp(c->subs[i].topic, topic) == 0) {
                handler = c->subs[i].handler;
                userdata = c->subs[i].userdata;
                break;
            }
        }
#ifdef _WIN32
        LeaveCriticalSection(&c->subs_cs);
#else
        pthread_mutex_unlock(&c->subs_mtx);
#endif

        if (handler)
            handler(topic, data, userdata);

        free(topic);
        free(data);

    } else if (strcmp(n->method, "iframe.message") == 0 && n->params_json) {
        char *data = json_get_value(n->params_json, "data");
        bt_iframe_message_handler handler = c->iframe_handler;
        void *userdata = c->iframe_userdata;

        if (handler && data)
            handler(data, userdata);

        free(data);
    }
}

#ifdef _WIN32
static unsigned __stdcall reader_thread_func(void *arg)
#else
static void *reader_thread_func(void *arg)
#endif
{
    bt_client *c = (bt_client *)arg;

    while (atomic_load(&c->running)) {
        /* Ensure buffer has room for at least 1024 more bytes */
        if (c->recv_len + 1024 > c->recv_cap) {
            size_t new_cap = c->recv_cap * 2;
            char *new_buf = (char *)realloc(c->recv_buf, new_cap);
            if (!new_buf) {
                atomic_store(&c->running, false);
                break;
            }
            c->recv_buf = new_buf;
            c->recv_cap = new_cap;
        }

#ifdef _WIN32
        int n = recv(c->sock, c->recv_buf + c->recv_len,
                     (int)(c->recv_cap - c->recv_len - 1), 0);
        if (n <= 0) {
            atomic_store(&c->running, false);
            break;
        }
#else
        ssize_t n = recv(c->sock, c->recv_buf + c->recv_len,
                         c->recv_cap - c->recv_len - 1, 0);
        if (n <= 0) {
            atomic_store(&c->running, false);
            break;
        }
#endif
        c->recv_len += (size_t)n;
        c->recv_buf[c->recv_len] = '\0';

        /* Process all complete newline-delimited messages */
        char *start = c->recv_buf;
        char *newline;
        while ((newline = strchr(start, '\n')) != NULL) {
            *newline = '\0';
            if (newline > start)
                process_line(c, start);
            start = newline + 1;
        }

        /* Move remaining partial data to buffer front */
        if (start > c->recv_buf) {
            size_t remaining = c->recv_len - (size_t)(start - c->recv_buf);
            if (remaining > 0)
                memmove(c->recv_buf, start, remaining);
            c->recv_len = remaining;
            c->recv_buf[c->recv_len] = '\0';
        }
    }

    /* Wake all pending requests so they do not hang indefinitely */
    for (int i = 0; i < MAX_PENDING_REQUESTS; i++) {
        pending_request *pr = &c->pending[i];
#ifdef _WIN32
        EnterCriticalSection(&pr->cs);
        if (pr->id != 0 && !pr->ready) {
            WakeConditionVariable(&pr->cv);
        }
        LeaveCriticalSection(&pr->cs);
#else
        pthread_mutex_lock(&pr->mtx);
        if (pr->id != 0 && !pr->ready) {
            pthread_cond_signal(&pr->cond);
        }
        pthread_mutex_unlock(&pr->mtx);
#endif
    }

#ifdef _WIN32
    return 0;
#else
    return NULL;
#endif
}

/* ── RPC helpers ─────────────────────────────────────────────────────────── */

static bt_error client_rpc(bt_client *c, const char *method,
                           const char *params_json, jsonrpc_response *resp)
{
    int64_t id = pending_alloc(c);
    if (id == 0)
        return BT_ERR_NOMEM;

    char *msg = jsonrpc_build_request(method, params_json, id);
    if (!msg)
        return BT_ERR_NOMEM;

    bt_error err = client_send_raw(c, msg, strlen(msg));
    free(msg);
    if (err != BT_OK)
        return err;

    err = pending_wait(c, id, resp);
    if (err != BT_OK)
        return err;

    if (resp->is_error)
        return BT_ERR_RPC;

    return BT_OK;
}

static bt_error client_rpc_simple(bt_client *c, const char *method,
                                  const char *params_json)
{
    jsonrpc_response resp;
    bt_error err = client_rpc(c, method, params_json, &resp);
    jsonrpc_response_free(&resp);
    return err;
}

/* ── Connection ──────────────────────────────────────────────────────────── */

static bt_error client_create(bt_client **out, const char *socket_path,
                               const char *auth_key)
{
    if (!out || !socket_path || !auth_key)
        return BT_ERR_CONNECT;

    *out = NULL;

    bt_client *c = (bt_client *)calloc(1, sizeof(bt_client));
    if (!c)
        return BT_ERR_NOMEM;

    c->sock = INVALID_SOCK;
    atomic_store(&c->running, false);
    atomic_store(&c->next_id, 0);
    c->nsubs = 0;
    c->iframe_handler = NULL;
    c->iframe_userdata = NULL;

#ifdef _WIN32
    InitializeCriticalSection(&c->write_cs);
    InitializeCriticalSection(&c->subs_cs);
#else
    pthread_mutex_init(&c->write_mtx, NULL);
    pthread_mutex_init(&c->subs_mtx, NULL);
#endif

    for (int i = 0; i < MAX_PENDING_REQUESTS; i++)
        pending_init(&c->pending[i]);

    c->recv_cap = READ_BUF_INITIAL;
    c->recv_buf = (char *)malloc(c->recv_cap);
    if (!c->recv_buf) {
        bt_close(c);
        return BT_ERR_NOMEM;
    }
    c->recv_len = 0;
    c->recv_buf[0] = '\0';

    /* ── Connect socket ───────────────────────────────────────────────── */

#ifdef _WIN32
    {
        WSADATA wsa;
        WSAStartup(MAKEWORD(2, 2), &wsa);

        c->sock = socket(AF_UNIX, SOCK_STREAM, 0);
        if (c->sock == INVALID_SOCKET) {
            bt_close(c);
            return BT_ERR_CONNECT;
        }

        struct sockaddr_un addr;
        memset(&addr, 0, sizeof(addr));
        addr.sun_family = AF_UNIX;
        strncpy(addr.sun_path, socket_path, sizeof(addr.sun_path) - 1);

        if (connect(c->sock, (struct sockaddr *)&addr, sizeof(addr)) == SOCKET_ERROR) {
            bt_close(c);
            return BT_ERR_CONNECT;
        }
    }
#else
    {
        c->sock = socket(AF_UNIX, SOCK_STREAM, 0);
        if (c->sock < 0) {
            bt_close(c);
            return BT_ERR_CONNECT;
        }

        struct sockaddr_un addr;
        memset(&addr, 0, sizeof(addr));
        addr.sun_family = AF_UNIX;

        if (strlen(socket_path) >= sizeof(addr.sun_path)) {
            bt_close(c);
            return BT_ERR_CONNECT;
        }
        strncpy(addr.sun_path, socket_path, sizeof(addr.sun_path) - 1);

        if (connect(c->sock, (struct sockaddr *)&addr, sizeof(addr)) < 0) {
            bt_close(c);
            return BT_ERR_CONNECT;
        }
    }
#endif

    /* ── Start reader thread ──────────────────────────────────────────── */

    atomic_store(&c->running, true);

#ifdef _WIN32
    c->reader_thread = (HANDLE)_beginthreadex(NULL, 0, reader_thread_func,
                                               c, 0, NULL);
    if (!c->reader_thread) {
        atomic_store(&c->running, false);
        bt_close(c);
        return BT_ERR_CONNECT;
    }
#else
    if (pthread_create(&c->reader_thread, NULL, reader_thread_func, c) != 0) {
        atomic_store(&c->running, false);
        bt_close(c);
        return BT_ERR_CONNECT;
    }
#endif

    /* ── Authenticate ─────────────────────────────────────────────────── */

    char *escaped_key = json_escape_string(auth_key);
    if (!escaped_key) {
        bt_close(c);
        return BT_ERR_NOMEM;
    }

    size_t params_len = strlen("{\"key\":}") + strlen(escaped_key) + 1;
    char *params = (char *)malloc(params_len);
    if (!params) {
        free(escaped_key);
        bt_close(c);
        return BT_ERR_NOMEM;
    }
    snprintf(params, params_len, "{\"key\":%s}", escaped_key);
    free(escaped_key);

    jsonrpc_response auth_resp;
    bt_error err = client_rpc(c, "auth", params, &auth_resp);
    free(params);

    if (err != BT_OK) {
        bt_error final_err = (err == BT_ERR_RPC) ? BT_ERR_AUTH : err;
        jsonrpc_response_free(&auth_resp);
        bt_close(c);
        return final_err;
    }

    jsonrpc_response_free(&auth_resp);
    *out = c;
    return BT_OK;
}

bt_error bt_connect(bt_client **out)
{
    const char *socket_path = getenv("BEAGLE_TERMINAL_SOCKET");
    const char *auth_key = getenv("BEAGLE_TERMINAL_AUTH");

    if (!socket_path || !auth_key || !socket_path[0] || !auth_key[0])
        return BT_ERR_CONNECT;

    return client_create(out, socket_path, auth_key);
}

bt_error bt_connect_to(bt_client **out, const char *socket_path,
                       const char *auth_key)
{
    return client_create(out, socket_path, auth_key);
}

void bt_close(bt_client *client)
{
    if (!client)
        return;

    atomic_store(&client->running, false);

    /* Shut down socket to unblock recv() in reader thread */
    if (client->sock != INVALID_SOCK) {
#ifdef _WIN32
        shutdown(client->sock, SD_BOTH);
        CLOSESOCKET(client->sock);
#else
        shutdown(client->sock, SHUT_RDWR);
        CLOSESOCKET(client->sock);
#endif
        client->sock = INVALID_SOCK;
    }

    /* Join reader thread */
#ifdef _WIN32
    if (client->reader_thread) {
        WaitForSingleObject(client->reader_thread, 5000);
        CloseHandle(client->reader_thread);
        client->reader_thread = NULL;
    }
#else
    if (client->reader_thread) {
        pthread_join(client->reader_thread, NULL);
        client->reader_thread = 0;
    }
#endif

    for (int i = 0; i < MAX_PENDING_REQUESTS; i++)
        pending_destroy(&client->pending[i]);

    for (int i = 0; i < client->nsubs; i++)
        free(client->subs[i].topic);

#ifdef _WIN32
    DeleteCriticalSection(&client->write_cs);
    DeleteCriticalSection(&client->subs_cs);
#else
    pthread_mutex_destroy(&client->write_mtx);
    pthread_mutex_destroy(&client->subs_mtx);
#endif

    free(client->recv_buf);
    free(client);
}

/* ── Session ─────────────────────────────────────────────────────────────── */

bt_error bt_session_info(bt_client *client, char **session_id,
                         char **socket_path, int *connected_clients)
{
    if (!client)
        return BT_ERR_SEND;

    if (session_id)        *session_id = NULL;
    if (socket_path)       *socket_path = NULL;
    if (connected_clients) *connected_clients = 0;

    jsonrpc_response resp;
    bt_error err = client_rpc(client, "session.info", NULL, &resp);
    if (err != BT_OK) {
        jsonrpc_response_free(&resp);
        return err;
    }

    if (resp.result_json) {
        if (session_id)
            *session_id = json_get_string(resp.result_json, "sessionId");
        if (socket_path)
            *socket_path = json_get_string(resp.result_json, "socketPath");
        if (connected_clients)
            json_get_int(resp.result_json, "connectedClients", connected_clients);
    }

    jsonrpc_response_free(&resp);
    return BT_OK;
}

/* ── Iframe ──────────────────────────────────────────────────────────────── */

bt_error bt_iframe_request_srcdoc(bt_client *client, const char *content,
                                  const char *title)
{
    if (!client || !content)
        return BT_ERR_SEND;

    char *esc_content = json_escape_string(content);
    if (!esc_content)
        return BT_ERR_NOMEM;

    strbuf sb;
    if (!strbuf_init(&sb, strlen(esc_content) + 128)) {
        free(esc_content);
        return BT_ERR_NOMEM;
    }

    bool ok = true;
    ok = ok && strbuf_append_str(&sb, "{\"mode\":\"srcdoc\",\"content\":");
    ok = ok && strbuf_append_str(&sb, esc_content);
    free(esc_content);

    if (ok && title) {
        char *esc_title = json_escape_string(title);
        if (!esc_title) {
            strbuf_free(&sb);
            return BT_ERR_NOMEM;
        }
        ok = ok && strbuf_append_str(&sb, ",\"title\":");
        ok = ok && strbuf_append_str(&sb, esc_title);
        free(esc_title);
    }

    ok = ok && strbuf_append_char(&sb, '}');

    if (!ok) {
        strbuf_free(&sb);
        return BT_ERR_NOMEM;
    }

    char *params = strbuf_take(&sb);
    bt_error err = client_rpc_simple(client, "iframe.request", params);
    free(params);
    return err;
}

bt_error bt_iframe_request_src(bt_client *client, const char *url,
                               const char *title)
{
    if (!client || !url)
        return BT_ERR_SEND;

    char *esc_url = json_escape_string(url);
    if (!esc_url)
        return BT_ERR_NOMEM;

    strbuf sb;
    if (!strbuf_init(&sb, strlen(esc_url) + 128)) {
        free(esc_url);
        return BT_ERR_NOMEM;
    }

    bool ok = true;
    ok = ok && strbuf_append_str(&sb, "{\"mode\":\"src\",\"url\":");
    ok = ok && strbuf_append_str(&sb, esc_url);
    free(esc_url);

    if (ok && title) {
        char *esc_title = json_escape_string(title);
        if (!esc_title) {
            strbuf_free(&sb);
            return BT_ERR_NOMEM;
        }
        ok = ok && strbuf_append_str(&sb, ",\"title\":");
        ok = ok && strbuf_append_str(&sb, esc_title);
        free(esc_title);
    }

    ok = ok && strbuf_append_char(&sb, '}');

    if (!ok) {
        strbuf_free(&sb);
        return BT_ERR_NOMEM;
    }

    char *params = strbuf_take(&sb);
    bt_error err = client_rpc_simple(client, "iframe.request", params);
    free(params);
    return err;
}

bt_error bt_iframe_release(bt_client *client)
{
    if (!client)
        return BT_ERR_SEND;
    return client_rpc_simple(client, "iframe.release", NULL);
}

bt_error bt_iframe_post_message(bt_client *client, const char *data_json)
{
    if (!client || !data_json)
        return BT_ERR_SEND;

    size_t params_len = strlen("{\"data\":}") + strlen(data_json) + 1;
    char *params = (char *)malloc(params_len);
    if (!params)
        return BT_ERR_NOMEM;
    snprintf(params, params_len, "{\"data\":%s}", data_json);

    bt_error err = client_rpc_simple(client, "iframe.postMessage", params);
    free(params);
    return err;
}

bt_error bt_iframe_on_message(bt_client *client,
                              bt_iframe_message_handler handler,
                              void *userdata)
{
    if (!client)
        return BT_ERR_SEND;

    client->iframe_handler = handler;
    client->iframe_userdata = userdata;
    return BT_OK;
}

/* ── Events ──────────────────────────────────────────────────────────────── */

bt_error bt_event_publish(bt_client *client, const char *topic,
                          const char *data_json)
{
    if (!client || !topic)
        return BT_ERR_SEND;

    char *esc_topic = json_escape_string(topic);
    if (!esc_topic)
        return BT_ERR_NOMEM;

    strbuf sb;
    if (!strbuf_init(&sb, strlen(esc_topic) +
                     (data_json ? strlen(data_json) : 0) + 64)) {
        free(esc_topic);
        return BT_ERR_NOMEM;
    }

    bool ok = true;
    ok = ok && strbuf_append_str(&sb, "{\"topic\":");
    ok = ok && strbuf_append_str(&sb, esc_topic);
    free(esc_topic);

    if (ok && data_json) {
        ok = ok && strbuf_append_str(&sb, ",\"data\":");
        ok = ok && strbuf_append_str(&sb, data_json);
    }

    ok = ok && strbuf_append_char(&sb, '}');

    if (!ok) {
        strbuf_free(&sb);
        return BT_ERR_NOMEM;
    }

    char *params = strbuf_take(&sb);
    bt_error err = client_rpc_simple(client, "event.publish", params);
    free(params);
    return err;
}

bt_error bt_event_subscribe(bt_client *client, const char *topic,
                            bt_event_handler handler, void *userdata)
{
    if (!client || !topic || !handler)
        return BT_ERR_SEND;

    /* Build and send the subscribe RPC */
    char *esc_topic = json_escape_string(topic);
    if (!esc_topic)
        return BT_ERR_NOMEM;

    size_t params_len = strlen("{\"topic\":}") + strlen(esc_topic) + 1;
    char *params = (char *)malloc(params_len);
    if (!params) {
        free(esc_topic);
        return BT_ERR_NOMEM;
    }
    snprintf(params, params_len, "{\"topic\":%s}", esc_topic);
    free(esc_topic);

    bt_error err = client_rpc_simple(client, "event.subscribe", params);
    free(params);
    if (err != BT_OK)
        return err;

    /* Register the handler locally */
#ifdef _WIN32
    EnterCriticalSection(&client->subs_cs);
#else
    pthread_mutex_lock(&client->subs_mtx);
#endif

    /* Check if already subscribed — replace handler */
    bool found = false;
    for (int i = 0; i < client->nsubs; i++) {
        if (client->subs[i].topic && strcmp(client->subs[i].topic, topic) == 0) {
            client->subs[i].handler = handler;
            client->subs[i].userdata = userdata;
            found = true;
            break;
        }
    }

    if (!found) {
        if (client->nsubs >= MAX_EVENT_SUBS) {
#ifdef _WIN32
            LeaveCriticalSection(&client->subs_cs);
#else
            pthread_mutex_unlock(&client->subs_mtx);
#endif
            return BT_ERR_NOMEM;
        }

        client->subs[client->nsubs].topic = strdup(topic);
        if (!client->subs[client->nsubs].topic) {
#ifdef _WIN32
            LeaveCriticalSection(&client->subs_cs);
#else
            pthread_mutex_unlock(&client->subs_mtx);
#endif
            return BT_ERR_NOMEM;
        }
        client->subs[client->nsubs].handler = handler;
        client->subs[client->nsubs].userdata = userdata;
        client->nsubs++;
    }

#ifdef _WIN32
    LeaveCriticalSection(&client->subs_cs);
#else
    pthread_mutex_unlock(&client->subs_mtx);
#endif
    return BT_OK;
}

bt_error bt_event_unsubscribe(bt_client *client, const char *topic)
{
    if (!client || !topic)
        return BT_ERR_SEND;

    char *esc_topic = json_escape_string(topic);
    if (!esc_topic)
        return BT_ERR_NOMEM;

    size_t params_len = strlen("{\"topic\":}") + strlen(esc_topic) + 1;
    char *params = (char *)malloc(params_len);
    if (!params) {
        free(esc_topic);
        return BT_ERR_NOMEM;
    }
    snprintf(params, params_len, "{\"topic\":%s}", esc_topic);
    free(esc_topic);

    bt_error err = client_rpc_simple(client, "event.unsubscribe", params);
    free(params);
    if (err != BT_OK)
        return err;

    /* Remove local handler */
#ifdef _WIN32
    EnterCriticalSection(&client->subs_cs);
#else
    pthread_mutex_lock(&client->subs_mtx);
#endif

    for (int i = 0; i < client->nsubs; i++) {
        if (client->subs[i].topic && strcmp(client->subs[i].topic, topic) == 0) {
            free(client->subs[i].topic);
            client->subs[i] = client->subs[client->nsubs - 1];
            client->nsubs--;
            break;
        }
    }

#ifdef _WIN32
    LeaveCriticalSection(&client->subs_cs);
#else
    pthread_mutex_unlock(&client->subs_mtx);
#endif
    return BT_OK;
}

/* ── Background ──────────────────────────────────────────────────────────── */

bt_error bt_background_start(bt_client *client, const char *command,
                             const char **args, int nargs, const char *cwd,
                             char **request_id)
{
    if (!client || !command)
        return BT_ERR_SEND;

    if (request_id)
        *request_id = NULL;

    char *esc_command = json_escape_string(command);
    if (!esc_command)
        return BT_ERR_NOMEM;

    strbuf sb;
    if (!strbuf_init(&sb, 256)) {
        free(esc_command);
        return BT_ERR_NOMEM;
    }

    bool ok = true;
    ok = ok && strbuf_append_str(&sb, "{\"command\":");
    ok = ok && strbuf_append_str(&sb, esc_command);
    free(esc_command);

    /* Args array */
    if (ok && args && nargs > 0) {
        ok = ok && strbuf_append_str(&sb, ",\"args\":[");
        for (int i = 0; ok && i < nargs; i++) {
            if (i > 0)
                ok = ok && strbuf_append_char(&sb, ',');
            char *esc_arg = json_escape_string(args[i]);
            if (!esc_arg) {
                strbuf_free(&sb);
                return BT_ERR_NOMEM;
            }
            ok = ok && strbuf_append_str(&sb, esc_arg);
            free(esc_arg);
        }
        ok = ok && strbuf_append_char(&sb, ']');
    }

    /* Working directory */
    if (ok && cwd) {
        char *esc_cwd = json_escape_string(cwd);
        if (!esc_cwd) {
            strbuf_free(&sb);
            return BT_ERR_NOMEM;
        }
        ok = ok && strbuf_append_str(&sb, ",\"cwd\":");
        ok = ok && strbuf_append_str(&sb, esc_cwd);
        free(esc_cwd);
    }

    ok = ok && strbuf_append_char(&sb, '}');

    if (!ok) {
        strbuf_free(&sb);
        return BT_ERR_NOMEM;
    }

    char *params = strbuf_take(&sb);

    jsonrpc_response resp;
    bt_error err = client_rpc(client, "background.start", params, &resp);
    free(params);

    if (err != BT_OK) {
        jsonrpc_response_free(&resp);
        return err;
    }

    if (request_id && resp.result_json)
        *request_id = json_get_string(resp.result_json, "requestId");

    jsonrpc_response_free(&resp);
    return BT_OK;
}

/* ── Memory management ───────────────────────────────────────────────────── */

void bt_free(void *ptr)
{
    free(ptr);
}

const char *bt_error_string(bt_error err)
{
    switch (err) {
    case BT_OK:          return "Success";
    case BT_ERR_CONNECT: return "Failed to connect to terminal socket";
    case BT_ERR_AUTH:    return "Authentication failed";
    case BT_ERR_SEND:    return "Failed to send message";
    case BT_ERR_RECV:    return "Failed to receive response";
    case BT_ERR_TIMEOUT: return "Response timed out";
    case BT_ERR_PARSE:   return "Failed to parse JSON response";
    case BT_ERR_RPC:     return "JSON-RPC error returned by server";
    case BT_ERR_NOMEM:   return "Memory allocation failed";
    default:             return "Unknown error";
    }
}
