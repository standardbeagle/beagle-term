/**
 * @file test_jsonrpc.c
 * @brief Unit tests for the JSON-RPC message construction and parsing layer.
 *
 * These tests exercise the internal jsonrpc_* functions and json_* helpers
 * without requiring a socket connection. They validate:
 *   - JSON string escaping / unescaping
 *   - JSON-RPC request building
 *   - JSON-RPC response parsing (success and error)
 *   - JSON-RPC notification parsing
 *   - JSON object key extraction (string, int, raw value)
 *   - Edge cases (empty strings, special characters, missing fields)
 *
 * A simple test framework is embedded (assert + counter) to avoid
 * external test library dependencies.
 */

#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <stdbool.h>

/* Include the internal header to access jsonrpc functions */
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
            tests_passed--; /* undo the pre-increment in run_test */ \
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

/* ── json_escape_string tests ────────────────────────────────────────────── */

TEST(escape_simple_string)
{
    char *s = json_escape_string("hello");
    ASSERT(s != NULL);
    ASSERT_STR_EQ(s, "\"hello\"");
    free(s);
}

TEST(escape_empty_string)
{
    char *s = json_escape_string("");
    ASSERT(s != NULL);
    ASSERT_STR_EQ(s, "\"\"");
    free(s);
}

TEST(escape_special_characters)
{
    char *s = json_escape_string("line1\nline2\ttab \"quoted\" back\\slash");
    ASSERT(s != NULL);
    ASSERT_STR_EQ(s, "\"line1\\nline2\\ttab \\\"quoted\\\" back\\\\slash\"");
    free(s);
}

TEST(escape_control_characters)
{
    /* \x01 should be escaped as \u0001 */
    char input[] = {'\x01', '\x1f', '\0'};
    char *s = json_escape_string(input);
    ASSERT(s != NULL);
    ASSERT_STR_EQ(s, "\"\\u0001\\u001f\"");
    free(s);
}

TEST(escape_null_returns_null)
{
    char *s = json_escape_string(NULL);
    ASSERT(s == NULL);
}

TEST(escape_utf8_passthrough)
{
    /* UTF-8 bytes should pass through unchanged */
    char *s = json_escape_string("\xc3\xa9"); /* e-acute */
    ASSERT(s != NULL);
    ASSERT_STR_EQ(s, "\"\xc3\xa9\"");
    free(s);
}

/* ── json_get_string tests ───────────────────────────────────────────────── */

TEST(get_string_basic)
{
    char *s = json_get_string("{\"name\":\"alice\"}", "name");
    ASSERT(s != NULL);
    ASSERT_STR_EQ(s, "alice");
    free(s);
}

TEST(get_string_with_escapes)
{
    char *s = json_get_string("{\"msg\":\"hello\\nworld\"}", "msg");
    ASSERT(s != NULL);
    ASSERT_STR_EQ(s, "hello\nworld");
    free(s);
}

TEST(get_string_missing_key)
{
    char *s = json_get_string("{\"name\":\"alice\"}", "age");
    ASSERT(s == NULL);
}

TEST(get_string_not_string_value)
{
    char *s = json_get_string("{\"count\":42}", "count");
    ASSERT(s == NULL);
}

TEST(get_string_multiple_keys)
{
    const char *json = "{\"a\":\"first\",\"b\":\"second\",\"c\":\"third\"}";
    char *a = json_get_string(json, "a");
    char *b = json_get_string(json, "b");
    char *c = json_get_string(json, "c");
    ASSERT_STR_EQ(a, "first");
    ASSERT_STR_EQ(b, "second");
    ASSERT_STR_EQ(c, "third");
    free(a);
    free(b);
    free(c);
}

TEST(get_string_with_whitespace)
{
    char *s = json_get_string("{ \"name\" : \"bob\" }", "name");
    ASSERT(s != NULL);
    ASSERT_STR_EQ(s, "bob");
    free(s);
}

/* ── json_get_int tests ──────────────────────────────────────────────────── */

TEST(get_int_basic)
{
    int val = -1;
    bool ok = json_get_int("{\"count\":42}", "count", &val);
    ASSERT(ok);
    ASSERT_INT_EQ(val, 42);
}

TEST(get_int_negative)
{
    int val = 0;
    bool ok = json_get_int("{\"offset\":-10}", "offset", &val);
    ASSERT(ok);
    ASSERT_INT_EQ(val, -10);
}

TEST(get_int_zero)
{
    int val = -1;
    bool ok = json_get_int("{\"x\":0}", "x", &val);
    ASSERT(ok);
    ASSERT_INT_EQ(val, 0);
}

TEST(get_int_missing_key)
{
    int val = 0;
    bool ok = json_get_int("{\"a\":1}", "b", &val);
    ASSERT(!ok);
}

TEST(get_int_string_value)
{
    int val = 0;
    bool ok = json_get_int("{\"x\":\"hello\"}", "x", &val);
    ASSERT(!ok);
}

/* ── json_get_value tests ────────────────────────────────────────────────── */

TEST(get_value_string)
{
    char *v = json_get_value("{\"k\":\"hello\"}", "k");
    ASSERT(v != NULL);
    ASSERT_STR_EQ(v, "\"hello\"");
    free(v);
}

TEST(get_value_number)
{
    char *v = json_get_value("{\"k\":123}", "k");
    ASSERT(v != NULL);
    ASSERT_STR_EQ(v, "123");
    free(v);
}

TEST(get_value_boolean)
{
    char *v = json_get_value("{\"k\":true}", "k");
    ASSERT(v != NULL);
    ASSERT_STR_EQ(v, "true");
    free(v);
}

TEST(get_value_null)
{
    char *v = json_get_value("{\"k\":null}", "k");
    ASSERT(v != NULL);
    ASSERT_STR_EQ(v, "null");
    free(v);
}

TEST(get_value_object)
{
    char *v = json_get_value("{\"k\":{\"nested\":1}}", "k");
    ASSERT(v != NULL);
    ASSERT_STR_EQ(v, "{\"nested\":1}");
    free(v);
}

TEST(get_value_array)
{
    char *v = json_get_value("{\"k\":[1,2,3]}", "k");
    ASSERT(v != NULL);
    ASSERT_STR_EQ(v, "[1,2,3]");
    free(v);
}

TEST(get_value_missing)
{
    char *v = json_get_value("{\"a\":1}", "b");
    ASSERT(v == NULL);
}

/* ── jsonrpc_build_request tests ─────────────────────────────────────────── */

TEST(build_request_no_params)
{
    char *msg = jsonrpc_build_request("session.info", NULL, 1);
    ASSERT(msg != NULL);

    /* Verify it contains expected fragments */
    ASSERT(strstr(msg, "\"jsonrpc\":\"2.0\"") != NULL);
    ASSERT(strstr(msg, "\"id\":1") != NULL);
    ASSERT(strstr(msg, "\"method\":\"session.info\"") != NULL);
    ASSERT(strstr(msg, "\"params\"") == NULL);

    /* Must end with \n */
    size_t len = strlen(msg);
    ASSERT(msg[len - 1] == '\n');

    free(msg);
}

TEST(build_request_with_params)
{
    char *msg = jsonrpc_build_request("auth", "{\"key\":\"abc123\"}", 42);
    ASSERT(msg != NULL);
    ASSERT(strstr(msg, "\"id\":42") != NULL);
    ASSERT(strstr(msg, "\"method\":\"auth\"") != NULL);
    ASSERT(strstr(msg, "\"params\":{\"key\":\"abc123\"}") != NULL);
    free(msg);
}

TEST(build_request_null_method_returns_null)
{
    char *msg = jsonrpc_build_request(NULL, NULL, 1);
    ASSERT(msg == NULL);
}

/* ── jsonrpc_parse_response tests ────────────────────────────────────────── */

TEST(parse_success_response)
{
    const char *line =
        "{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{\"authenticated\":true}}";

    jsonrpc_response resp;
    bool ok = jsonrpc_parse_response(line, &resp);
    ASSERT(ok);
    ASSERT(!resp.is_error);
    ASSERT_INT_EQ((int)resp.id, 1);
    ASSERT(resp.result_json != NULL);
    ASSERT(strstr(resp.result_json, "\"authenticated\":true") != NULL);
    jsonrpc_response_free(&resp);
}

TEST(parse_error_response)
{
    const char *line =
        "{\"jsonrpc\":\"2.0\",\"id\":5,"
        "\"error\":{\"code\":-32001,\"message\":\"Authentication failed\"}}";

    jsonrpc_response resp;
    bool ok = jsonrpc_parse_response(line, &resp);
    ASSERT(ok);
    ASSERT(resp.is_error);
    ASSERT_INT_EQ((int)resp.id, 5);
    ASSERT_INT_EQ(resp.error_code, -32001);
    ASSERT(resp.error_message != NULL);
    ASSERT_STR_EQ(resp.error_message, "Authentication failed");
    jsonrpc_response_free(&resp);
}

TEST(parse_response_missing_jsonrpc)
{
    const char *line = "{\"id\":1,\"result\":true}";
    jsonrpc_response resp;
    bool ok = jsonrpc_parse_response(line, &resp);
    ASSERT(!ok);
}

TEST(parse_response_missing_id)
{
    /* No id means it is a notification, not a response */
    const char *line = "{\"jsonrpc\":\"2.0\",\"result\":true}";
    jsonrpc_response resp;
    bool ok = jsonrpc_parse_response(line, &resp);
    ASSERT(!ok);
}

TEST(parse_response_with_whitespace)
{
    const char *line =
        "  { \"jsonrpc\" : \"2.0\" , \"id\" : 7 , \"result\" : { \"ok\" : true } } ";
    jsonrpc_response resp;
    bool ok = jsonrpc_parse_response(line, &resp);
    ASSERT(ok);
    ASSERT(!resp.is_error);
    ASSERT_INT_EQ((int)resp.id, 7);
    jsonrpc_response_free(&resp);
}

TEST(parse_response_null_input)
{
    jsonrpc_response resp;
    bool ok = jsonrpc_parse_response(NULL, &resp);
    ASSERT(!ok);
}

/* ── jsonrpc_parse_notification tests ────────────────────────────────────── */

TEST(parse_notification_event_delivery)
{
    const char *line =
        "{\"jsonrpc\":\"2.0\",\"method\":\"event.delivery\","
        "\"params\":{\"topic\":\"build.complete\",\"data\":{\"status\":\"ok\"}}}";

    jsonrpc_notification notif;
    bool ok = jsonrpc_parse_notification(line, &notif);
    ASSERT(ok);
    ASSERT_STR_EQ(notif.method, "event.delivery");
    ASSERT(notif.params_json != NULL);

    /* Verify we can extract topic from params */
    char *topic = json_get_string(notif.params_json, "topic");
    ASSERT(topic != NULL);
    ASSERT_STR_EQ(topic, "build.complete");
    free(topic);

    jsonrpc_notification_free(&notif);
}

TEST(parse_notification_iframe_message)
{
    const char *line =
        "{\"jsonrpc\":\"2.0\",\"method\":\"iframe.message\","
        "\"params\":{\"data\":{\"type\":\"click\",\"x\":10}}}";

    jsonrpc_notification notif;
    bool ok = jsonrpc_parse_notification(line, &notif);
    ASSERT(ok);
    ASSERT_STR_EQ(notif.method, "iframe.message");
    jsonrpc_notification_free(&notif);
}

TEST(parse_notification_no_params)
{
    const char *line =
        "{\"jsonrpc\":\"2.0\",\"method\":\"heartbeat\"}";

    jsonrpc_notification notif;
    bool ok = jsonrpc_parse_notification(line, &notif);
    ASSERT(ok);
    ASSERT_STR_EQ(notif.method, "heartbeat");
    ASSERT(notif.params_json == NULL);
    jsonrpc_notification_free(&notif);
}

TEST(parse_notification_rejects_response)
{
    /* Has "id" field — this is a response, not a notification */
    const char *line =
        "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"auth\","
        "\"params\":{\"key\":\"abc\"}}";

    jsonrpc_notification notif;
    bool ok = jsonrpc_parse_notification(line, &notif);
    ASSERT(!ok);
}

TEST(parse_notification_rejects_missing_method)
{
    const char *line = "{\"jsonrpc\":\"2.0\",\"params\":{}}";
    jsonrpc_notification notif;
    bool ok = jsonrpc_parse_notification(line, &notif);
    ASSERT(!ok);
}

/* ── Complex JSON parsing tests ──────────────────────────────────────────── */

TEST(parse_nested_object_in_result)
{
    const char *line =
        "{\"jsonrpc\":\"2.0\",\"id\":3,\"result\":"
        "{\"sessionId\":\"abc123\",\"socketPath\":\"/tmp/s.sock\","
        "\"connectedClients\":2}}";

    jsonrpc_response resp;
    bool ok = jsonrpc_parse_response(line, &resp);
    ASSERT(ok);
    ASSERT(!resp.is_error);

    char *sid = json_get_string(resp.result_json, "sessionId");
    ASSERT_STR_EQ(sid, "abc123");
    free(sid);

    char *sp = json_get_string(resp.result_json, "socketPath");
    ASSERT_STR_EQ(sp, "/tmp/s.sock");
    free(sp);

    int cc = -1;
    json_get_int(resp.result_json, "connectedClients", &cc);
    ASSERT_INT_EQ(cc, 2);

    jsonrpc_response_free(&resp);
}

TEST(parse_response_with_string_containing_braces)
{
    /* Verify the parser handles strings that contain { } correctly */
    const char *line =
        "{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":"
        "{\"html\":\"<div>{content}</div>\"}}";

    jsonrpc_response resp;
    bool ok = jsonrpc_parse_response(line, &resp);
    ASSERT(ok);

    char *html = json_get_string(resp.result_json, "html");
    ASSERT(html != NULL);
    ASSERT_STR_EQ(html, "<div>{content}</div>");
    free(html);

    jsonrpc_response_free(&resp);
}

TEST(round_trip_escape_unescape)
{
    const char *original = "hello \"world\" \\ \n\t end";
    char *escaped = json_escape_string(original);
    ASSERT(escaped != NULL);

    /* Build a JSON object containing the escaped string and extract it */
    size_t json_len = strlen("{\"v\":}") + strlen(escaped) + 1;
    char *json = malloc(json_len);
    ASSERT(json != NULL);
    snprintf(json, json_len, "{\"v\":%s}", escaped);

    char *recovered = json_get_string(json, "v");
    ASSERT(recovered != NULL);
    ASSERT_STR_EQ(recovered, original);

    free(escaped);
    free(json);
    free(recovered);
}

/* ── Main ────────────────────────────────────────────────────────────────── */

int main(void)
{
    printf("test_jsonrpc:\n");

    /* json_escape_string */
    run_test_escape_simple_string();
    run_test_escape_empty_string();
    run_test_escape_special_characters();
    run_test_escape_control_characters();
    run_test_escape_null_returns_null();
    run_test_escape_utf8_passthrough();

    /* json_get_string */
    run_test_get_string_basic();
    run_test_get_string_with_escapes();
    run_test_get_string_missing_key();
    run_test_get_string_not_string_value();
    run_test_get_string_multiple_keys();
    run_test_get_string_with_whitespace();

    /* json_get_int */
    run_test_get_int_basic();
    run_test_get_int_negative();
    run_test_get_int_zero();
    run_test_get_int_missing_key();
    run_test_get_int_string_value();

    /* json_get_value */
    run_test_get_value_string();
    run_test_get_value_number();
    run_test_get_value_boolean();
    run_test_get_value_null();
    run_test_get_value_object();
    run_test_get_value_array();
    run_test_get_value_missing();

    /* jsonrpc_build_request */
    run_test_build_request_no_params();
    run_test_build_request_with_params();
    run_test_build_request_null_method_returns_null();

    /* jsonrpc_parse_response */
    run_test_parse_success_response();
    run_test_parse_error_response();
    run_test_parse_response_missing_jsonrpc();
    run_test_parse_response_missing_id();
    run_test_parse_response_with_whitespace();
    run_test_parse_response_null_input();

    /* jsonrpc_parse_notification */
    run_test_parse_notification_event_delivery();
    run_test_parse_notification_iframe_message();
    run_test_parse_notification_no_params();
    run_test_parse_notification_rejects_response();
    run_test_parse_notification_rejects_missing_method();

    /* Complex parsing */
    run_test_parse_nested_object_in_result();
    run_test_parse_response_with_string_containing_braces();
    run_test_round_trip_escape_unescape();

    printf("\n  %d tests run, %d passed, %d failed\n\n",
           tests_run, tests_passed, tests_failed);

    return tests_failed > 0 ? 1 : 0;
}
