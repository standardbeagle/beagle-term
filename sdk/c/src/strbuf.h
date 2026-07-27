/**
 * @file strbuf.h
 * @brief Inline growable string buffer for internal use.
 *
 * This is a header-only implementation included by both jsonrpc.c and
 * client.c. All functions are declared static to avoid symbol conflicts
 * between translation units.
 */

#ifndef BEAGLETERM_STRBUF_H
#define BEAGLETERM_STRBUF_H

#include <stdbool.h>
#include <stddef.h>
#include <stdlib.h>
#include <string.h>

/**
 * Growable string buffer. All data is heap-allocated.
 * Initialize with strbuf_init(), release with strbuf_free() or strbuf_take().
 */
typedef struct {
    char   *data;
    size_t  len;
    size_t  cap;
} strbuf;

static bool strbuf_init(strbuf *sb, size_t initial_cap)
{
    sb->data = (char *)malloc(initial_cap);
    if (!sb->data)
        return false;
    sb->data[0] = '\0';
    sb->len = 0;
    sb->cap = initial_cap;
    return true;
}

static bool strbuf_ensure(strbuf *sb, size_t additional)
{
    size_t needed = sb->len + additional + 1;
    if (needed <= sb->cap)
        return true;

    size_t new_cap = sb->cap * 2;
    if (new_cap < needed)
        new_cap = needed;

    char *new_data = (char *)realloc(sb->data, new_cap);
    if (!new_data)
        return false;

    sb->data = new_data;
    sb->cap = new_cap;
    return true;
}

static bool strbuf_append(strbuf *sb, const char *str, size_t len)
{
    if (!strbuf_ensure(sb, len))
        return false;
    memcpy(sb->data + sb->len, str, len);
    sb->len += len;
    sb->data[sb->len] = '\0';
    return true;
}

static bool strbuf_append_str(strbuf *sb, const char *str)
{
    return strbuf_append(sb, str, strlen(str));
}

static bool strbuf_append_char(strbuf *sb, char c)
{
    return strbuf_append(sb, &c, 1);
}

/**
 * Takes ownership of the buffer data. The caller must free() the returned
 * pointer. The strbuf is left in a zeroed state.
 */
static char *strbuf_take(strbuf *sb)
{
    char *result = sb->data;
    sb->data = NULL;
    sb->len = 0;
    sb->cap = 0;
    return result;
}

static void strbuf_free(strbuf *sb)
{
    free(sb->data);
    sb->data = NULL;
    sb->len = 0;
    sb->cap = 0;
}

#endif /* BEAGLETERM_STRBUF_H */
