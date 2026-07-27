/**
 * @file jsonrpc.c
 * @brief JSON-RPC 2.0 message construction and parsing.
 *
 * Implements a minimal, dependency-free JSON builder and parser sufficient
 * for the BeagleTerm terminal socket protocol. Only the subset of JSON
 * needed by JSON-RPC 2.0 is supported: objects, strings, numbers, booleans,
 * null, and arrays of strings.
 *
 * Design decisions:
 *   - No external JSON library dependency (cJSON, jansson, etc.)
 *   - Handles UTF-8 pass-through; only ASCII control characters are escaped
 *   - Parser is strict enough for protocol use, not a general JSON parser
 *   - All returned strings are heap-allocated; callers must free()
 */

#include "internal.h"
#include "strbuf.h"

#include <ctype.h>
#include <errno.h>
#include <inttypes.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

/* ── JSON string escaping ────────────────────────────────────────────────── */

char *json_escape_string(const char *str)
{
    if (!str)
        return NULL;

    strbuf sb;
    if (!strbuf_init(&sb, strlen(str) + 16))
        return NULL;

    if (!strbuf_append_char(&sb, '"'))
        goto fail;

    for (const char *p = str; *p; p++) {
        unsigned char c = (unsigned char)*p;
        switch (c) {
        case '"':  if (!strbuf_append_str(&sb, "\\\"")) goto fail; break;
        case '\\': if (!strbuf_append_str(&sb, "\\\\")) goto fail; break;
        case '\b': if (!strbuf_append_str(&sb, "\\b"))  goto fail; break;
        case '\f': if (!strbuf_append_str(&sb, "\\f"))  goto fail; break;
        case '\n': if (!strbuf_append_str(&sb, "\\n"))  goto fail; break;
        case '\r': if (!strbuf_append_str(&sb, "\\r"))  goto fail; break;
        case '\t': if (!strbuf_append_str(&sb, "\\t"))  goto fail; break;
        default:
            if (c < 0x20) {
                /* Escape other ASCII control characters as \u00XX */
                char esc[8];
                snprintf(esc, sizeof(esc), "\\u%04x", c);
                if (!strbuf_append_str(&sb, esc))
                    goto fail;
            } else {
                /* Pass through printable ASCII and multi-byte UTF-8 */
                if (!strbuf_append_char(&sb, (char)c))
                    goto fail;
            }
            break;
        }
    }

    if (!strbuf_append_char(&sb, '"'))
        goto fail;

    return strbuf_take(&sb);

fail:
    strbuf_free(&sb);
    return NULL;
}

/* ── JSON string unescaping ──────────────────────────────────────────────── */

/**
 * Unescapes a JSON string value. Input must start and end with double quotes.
 * Returns a heap-allocated unescaped string, or NULL on error.
 */
static char *json_unescape_string(const char *start, size_t len)
{
    if (len < 2 || start[0] != '"' || start[len - 1] != '"')
        return NULL;

    const char *p = start + 1;
    const char *end = start + len - 1;

    strbuf sb;
    if (!strbuf_init(&sb, len))
        return NULL;

    while (p < end) {
        if (*p == '\\' && (p + 1) < end) {
            p++;
            switch (*p) {
            case '"':  strbuf_append_char(&sb, '"');  break;
            case '\\': strbuf_append_char(&sb, '\\'); break;
            case '/':  strbuf_append_char(&sb, '/');  break;
            case 'b':  strbuf_append_char(&sb, '\b'); break;
            case 'f':  strbuf_append_char(&sb, '\f'); break;
            case 'n':  strbuf_append_char(&sb, '\n'); break;
            case 'r':  strbuf_append_char(&sb, '\r'); break;
            case 't':  strbuf_append_char(&sb, '\t'); break;
            case 'u': {
                /* \uXXXX — decode as UTF-8 */
                if ((p + 4) >= end)
                    goto fail;
                unsigned int cp = 0;
                for (int i = 1; i <= 4; i++) {
                    char h = p[i];
                    cp <<= 4;
                    if (h >= '0' && h <= '9')      cp |= (unsigned)(h - '0');
                    else if (h >= 'a' && h <= 'f')  cp |= (unsigned)(h - 'a' + 10);
                    else if (h >= 'A' && h <= 'F')  cp |= (unsigned)(h - 'A' + 10);
                    else goto fail;
                }
                p += 4;

                /* Encode code point as UTF-8 */
                if (cp < 0x80) {
                    strbuf_append_char(&sb, (char)cp);
                } else if (cp < 0x800) {
                    strbuf_append_char(&sb, (char)(0xC0 | (cp >> 6)));
                    strbuf_append_char(&sb, (char)(0x80 | (cp & 0x3F)));
                } else {
                    strbuf_append_char(&sb, (char)(0xE0 | (cp >> 12)));
                    strbuf_append_char(&sb, (char)(0x80 | ((cp >> 6) & 0x3F)));
                    strbuf_append_char(&sb, (char)(0x80 | (cp & 0x3F)));
                }
                break;
            }
            default:
                strbuf_append_char(&sb, '\\');
                strbuf_append_char(&sb, *p);
                break;
            }
        } else {
            strbuf_append_char(&sb, *p);
        }
        p++;
    }

    return strbuf_take(&sb);

fail:
    strbuf_free(&sb);
    return NULL;
}

/* ── Minimal JSON parser helpers ─────────────────────────────────────────── */

static const char *skip_ws(const char *p)
{
    while (*p == ' ' || *p == '\t' || *p == '\n' || *p == '\r')
        p++;
    return p;
}

/**
 * Finds the end of a JSON string starting at the opening '"'.
 * Returns pointer past the closing '"', or NULL on error.
 */
static const char *skip_json_string(const char *p)
{
    if (*p != '"')
        return NULL;
    p++;
    while (*p) {
        if (*p == '\\') {
            p++;
            if (!*p)
                return NULL;
            p++;
        } else if (*p == '"') {
            return p + 1;
        } else {
            p++;
        }
    }
    return NULL;
}

/**
 * Skips a single JSON value (string, number, object, array, bool, null).
 * Returns pointer past the value, or NULL on error.
 */
static const char *skip_json_value(const char *p)
{
    p = skip_ws(p);
    if (!*p)
        return NULL;

    switch (*p) {
    case '"':
        return skip_json_string(p);

    case '{': {
        int depth = 1;
        p++;
        while (*p && depth > 0) {
            if (*p == '"') {
                p = skip_json_string(p);
                if (!p)
                    return NULL;
            } else {
                if (*p == '{') depth++;
                else if (*p == '}') depth--;
                p++;
            }
        }
        return (depth == 0) ? p : NULL;
    }

    case '[': {
        int depth = 1;
        p++;
        while (*p && depth > 0) {
            if (*p == '"') {
                p = skip_json_string(p);
                if (!p)
                    return NULL;
            } else {
                if (*p == '[') depth++;
                else if (*p == ']') depth--;
                p++;
            }
        }
        return (depth == 0) ? p : NULL;
    }

    default: {
        if (strncmp(p, "true", 4) == 0)  return p + 4;
        if (strncmp(p, "false", 5) == 0) return p + 5;
        if (strncmp(p, "null", 4) == 0)  return p + 4;
        /* Number */
        const char *start = p;
        if (*p == '-') p++;
        if (!((*p >= '0' && *p <= '9')))
            return (p > start) ? p : NULL;
        while (*p >= '0' && *p <= '9') p++;
        if (*p == '.') {
            p++;
            while (*p >= '0' && *p <= '9') p++;
        }
        if (*p == 'e' || *p == 'E') {
            p++;
            if (*p == '+' || *p == '-') p++;
            while (*p >= '0' && *p <= '9') p++;
        }
        return p;
    }
    }
}

/**
 * Finds a key in a JSON object and returns a pointer to the start of
 * its value. The input must point to the opening '{'.
 * Returns NULL if the key is not found.
 */
static const char *json_find_key(const char *json, const char *key)
{
    const char *p = skip_ws(json);
    if (*p != '{')
        return NULL;
    p = skip_ws(p + 1);

    size_t key_len = strlen(key);

    while (*p && *p != '}') {
        if (*p != '"')
            return NULL;
        const char *key_start = p + 1;
        const char *key_end = skip_json_string(p);
        if (!key_end)
            return NULL;

        /* Length of key content (between the quotes) */
        size_t this_key_len = (size_t)(key_end - key_start - 1);

        bool match = (this_key_len == key_len &&
                      memcmp(key_start, key, key_len) == 0);

        p = skip_ws(key_end);
        if (*p != ':')
            return NULL;
        p = skip_ws(p + 1);

        if (match)
            return p;

        p = skip_json_value(p);
        if (!p)
            return NULL;

        p = skip_ws(p);
        if (*p == ',')
            p = skip_ws(p + 1);
    }

    return NULL;
}

/* ── Public JSON helpers ─────────────────────────────────────────────────── */

char *json_get_string(const char *json, const char *key)
{
    const char *val = json_find_key(json, key);
    if (!val || *val != '"')
        return NULL;

    const char *end = skip_json_string(val);
    if (!end)
        return NULL;

    return json_unescape_string(val, (size_t)(end - val));
}

bool json_get_int(const char *json, const char *key, int *out)
{
    const char *val = json_find_key(json, key);
    if (!val)
        return false;

    if (*val != '-' && !(*val >= '0' && *val <= '9'))
        return false;

    char *endp;
    errno = 0;
    long v = strtol(val, &endp, 10);
    if (errno != 0 || endp == val)
        return false;

    *out = (int)v;
    return true;
}

char *json_get_value(const char *json, const char *key)
{
    const char *val = json_find_key(json, key);
    if (!val)
        return NULL;

    const char *end = skip_json_value(val);
    if (!end)
        return NULL;

    size_t len = (size_t)(end - val);
    char *result = (char *)malloc(len + 1);
    if (!result)
        return NULL;

    memcpy(result, val, len);
    result[len] = '\0';
    return result;
}

/* ── JSON-RPC request construction ───────────────────────────────────────── */

char *jsonrpc_build_request(const char *method, const char *params_json,
                            int64_t id)
{
    if (!method)
        return NULL;

    strbuf sb;
    if (!strbuf_init(&sb, 256))
        return NULL;

    char id_str[32];
    snprintf(id_str, sizeof(id_str), "%" PRId64, id);

    if (!strbuf_append_str(&sb, "{\"jsonrpc\":\"2.0\",\"id\":"))
        goto fail;
    if (!strbuf_append_str(&sb, id_str))
        goto fail;
    if (!strbuf_append_str(&sb, ",\"method\":"))
        goto fail;

    char *escaped_method = json_escape_string(method);
    if (!escaped_method)
        goto fail;
    bool ok = strbuf_append_str(&sb, escaped_method);
    free(escaped_method);
    if (!ok)
        goto fail;

    if (params_json) {
        if (!strbuf_append_str(&sb, ",\"params\":"))
            goto fail;
        if (!strbuf_append_str(&sb, params_json))
            goto fail;
    }

    if (!strbuf_append_str(&sb, "}\n"))
        goto fail;

    return strbuf_take(&sb);

fail:
    strbuf_free(&sb);
    return NULL;
}

/* ── JSON-RPC response parsing ───────────────────────────────────────────── */

bool jsonrpc_parse_response(const char *line, jsonrpc_response *resp)
{
    if (!line || !resp)
        return false;

    memset(resp, 0, sizeof(*resp));

    const char *p = skip_ws(line);
    if (*p != '{')
        return false;

    /* Check jsonrpc version */
    char *version = json_get_string(p, "jsonrpc");
    if (!version || strcmp(version, "2.0") != 0) {
        free(version);
        return false;
    }
    free(version);

    /* Must have an "id" field */
    int id_val = 0;
    if (!json_get_int(p, "id", &id_val))
        return false;
    resp->id = id_val;

    /* Check for "error" field */
    char *error_json = json_get_value(p, "error");
    if (error_json) {
        resp->is_error = true;
        json_get_int(error_json, "code", &resp->error_code);
        resp->error_message = json_get_string(error_json, "message");
        resp->result_json = NULL;
        free(error_json);
        return true;
    }

    /* Must have "result" field */
    char *result_json = json_get_value(p, "result");
    if (!result_json)
        return false;

    resp->is_error = false;
    resp->error_code = 0;
    resp->error_message = NULL;
    resp->result_json = result_json;
    return true;
}

/* ── JSON-RPC notification parsing ───────────────────────────────────────── */

bool jsonrpc_parse_notification(const char *line, jsonrpc_notification *notif)
{
    if (!line || !notif)
        return false;

    memset(notif, 0, sizeof(*notif));

    const char *p = skip_ws(line);
    if (*p != '{')
        return false;

    char *version = json_get_string(p, "jsonrpc");
    if (!version || strcmp(version, "2.0") != 0) {
        free(version);
        return false;
    }
    free(version);

    /* Must have "method" but NOT "id" */
    char *method = json_get_string(p, "method");
    if (!method)
        return false;

    int dummy;
    if (json_get_int(p, "id", &dummy)) {
        free(method);
        return false;
    }

    notif->method = method;
    notif->params_json = json_get_value(p, "params");
    return true;
}

/* ── Cleanup ─────────────────────────────────────────────────────────────── */

void jsonrpc_response_free(jsonrpc_response *resp)
{
    if (!resp)
        return;
    free(resp->error_message);
    resp->error_message = NULL;
    free(resp->result_json);
    resp->result_json = NULL;
}

void jsonrpc_notification_free(jsonrpc_notification *notif)
{
    if (!notif)
        return;
    free(notif->method);
    notif->method = NULL;
    free(notif->params_json);
    notif->params_json = NULL;
}
