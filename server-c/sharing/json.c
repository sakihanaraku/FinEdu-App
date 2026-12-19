#include "json.h"
#include "util.h"

#include <stdlib.h>
#include <string.h>

#define JSON_MAX_DEPTH 64

typedef struct {
    const unsigned char *s;
    size_t n;
    size_t i;
    int depth;
} JParser;

static void jp_ws(JParser *p) {
    while (p->i < p->n) {
        unsigned char c = p->s[p->i];
        if (c == ' ' || c == '\t' || c == '\n' || c == '\r') p->i++;
        else break;
    }
}
static JsonValue *jv_new(JsonType t) {
    JsonValue *v = xcalloc(1, sizeof(JsonValue));
    v->type = t;
    return v;
}
void json_free(JsonValue *v) {
    if (!v) return;
    if (v->type == JSON_STRING) free(v->str);
    else if (v->type == JSON_ARRAY) {
        for (size_t i = 0; i < v->nitems; i++) json_free(v->items[i]);
        free(v->items);
    } else if (v->type == JSON_OBJECT) {
        for (size_t i = 0; i < v->nkeys; i++) {
            free(v->keys[i]);
            json_free(v->values[i]);
        }
        free(v->keys);
        free(v->key_lens);
        free(v->values);
    }
    free(v);
}
static int hex4(JParser *p, unsigned *out) {
    if (p->i + 4 > p->n) return 0;
    unsigned v = 0;
    for (int k = 0; k < 4; k++) {
        unsigned char c = p->s[p->i + k];
        v <<= 4;
        if (c >= '0' && c <= '9') v |= c - '0';
        else if (c >= 'a' && c <= 'f') v |= c - 'a' + 10;
        else if (c >= 'A' && c <= 'F') v |= c - 'A' + 10;
        else return 0;
    }
    p->i += 4;
    *out = v;
    return 1;
}
static int parse_string_raw(JParser *p, char **out, size_t *out_len) {
    if (p->i >= p->n || p->s[p->i] != '"') return 0;
    p->i++;
    StrBuf sb;
    sb_init(&sb);
    for (;;) {
        if (p->i >= p->n) { sb_free(&sb); return 0; }
        unsigned char c = p->s[p->i];
        if (c == '"') { p->i++; break; }
        if (c < 0x20) { sb_free(&sb); return 0; }
        if (c == '\\') {
            p->i++;
            if (p->i >= p->n) { sb_free(&sb); return 0; }
            unsigned char e = p->s[p->i++];
            switch (e) {
                case '"': sb_append_char(&sb, '"'); break;
                case '\\': sb_append_char(&sb, '\\'); break;
                case '/': sb_append_char(&sb, '/'); break;
                case 'b': sb_append_char(&sb, '\b'); break;
                case 'f': sb_append_char(&sb, '\f'); break;
                case 'n': sb_append_char(&sb, '\n'); break;
                case 'r': sb_append_char(&sb, '\r'); break;
                case 't': sb_append_char(&sb, '\t'); break;
                case 'u': {
                    unsigned u = 0;
                    if (!hex4(p, &u)) { sb_free(&sb); return 0; }
                    uint32_t cp = u;
                    if (u >= 0xD800 && u <= 0xDBFF) {
                        if (p->i + 2 > p->n || p->s[p->i] != '\\' || p->s[p->i + 1] != 'u') { sb_free(&sb); return 0; }
                        p->i += 2;
                        unsigned lo = 0;
                        if (!hex4(p, &lo)) { sb_free(&sb); return 0; }
                        if (lo < 0xDC00 || lo > 0xDFFF) { sb_free(&sb); return 0; }
                        cp = 0x10000 + ((u - 0xD800) << 10) + (lo - 0xDC00);
                    } else if (u >= 0xDC00 && u <= 0xDFFF) {
                        sb_free(&sb);
                        return 0;
                    }
                    sb_append_cp(&sb, cp);
                    break;
                }
                default:
                    sb_free(&sb);
                    return 0;
            }
        } else {
            sb_append_char(&sb, (char)c);
            p->i++;
        }
    }
    sb_reserve(&sb, 0);
    sb.data[sb.len] = 0;
    *out = sb.data;
    *out_len = sb.len;
    return 1;
}
static JsonValue *parse_value(JParser *p);
static JsonValue *parse_array(JParser *p) {
    if (p->depth >= JSON_MAX_DEPTH) return NULL;
    p->depth++;
    p->i++; /* [ */
    JsonValue *v = jv_new(JSON_ARRAY);
    size_t cap = 0;
    jp_ws(p);
    if (p->i < p->n && p->s[p->i] == ']') { p->i++; p->depth--; return v; }
    for (;;) {
        jp_ws(p);
        JsonValue *item = parse_value(p);
        if (!item) { json_free(v); p->depth--; return NULL; }
        if (v->nitems == cap) {
            cap = cap ? cap * 2 : 4;
            v->items = xrealloc(v->items, cap * sizeof(JsonValue *));
        }
        v->items[v->nitems++] = item;
        jp_ws(p);
        if (p->i >= p->n) { json_free(v); p->depth--; return NULL; }
        if (p->s[p->i] == ',') { p->i++; continue; }
        if (p->s[p->i] == ']') { p->i++; break; }
        json_free(v); p->depth--; return NULL;
    }
    p->depth--;
    return v;
}
static JsonValue *parse_object(JParser *p) {
    if (p->depth >= JSON_MAX_DEPTH) return NULL;
    p->depth++;
    p->i++; /* { */
    JsonValue *v = jv_new(JSON_OBJECT);
    size_t cap = 0;
    jp_ws(p);
    if (p->i < p->n && p->s[p->i] == '}') { p->i++; p->depth--; return v; }
    for (;;) {
        jp_ws(p);
        char *key = NULL;
        size_t key_len = 0;
        if (!parse_string_raw(p, &key, &key_len)) { json_free(v); p->depth--; return NULL; }
        for (size_t k = 0; k < v->nkeys; k++) {
            if (v->key_lens[k] == key_len && memcmp(v->keys[k], key, key_len) == 0) {
                free(key); json_free(v); p->depth--; return NULL;
            }
        }
        jp_ws(p);
        if (p->i >= p->n || p->s[p->i] != ':') { free(key); json_free(v); p->depth--; return NULL; }
        p->i++;
        jp_ws(p);
        JsonValue *val = parse_value(p);
        if (!val) { free(key); json_free(v); p->depth--; return NULL; }
        if (v->nkeys == cap) {
            cap = cap ? cap * 2 : 4;
            v->keys = xrealloc(v->keys, cap * sizeof(char *));
            v->key_lens = xrealloc(v->key_lens, cap * sizeof(size_t));
            v->values = xrealloc(v->values, cap * sizeof(JsonValue *));
        }
        v->keys[v->nkeys] = key;
        v->key_lens[v->nkeys] = key_len;
        v->values[v->nkeys] = val;
        v->nkeys++;
        jp_ws(p);
        if (p->i >= p->n) { json_free(v); p->depth--; return NULL; }
        if (p->s[p->i] == ',') { p->i++; continue; }
        if (p->s[p->i] == '}') { p->i++; break; }
        json_free(v); p->depth--; return NULL;
    }
    p->depth--;
    return v;
}
static JsonValue *parse_number(JParser *p) {
    size_t start = p->i;
    int neg = 0;
    if (p->i < p->n && p->s[p->i] == '-') { neg = 1; p->i++; }
    if (p->i >= p->n) return NULL;
    if (p->s[p->i] == '0') {
        p->i++;
        if (p->i < p->n && p->s[p->i] >= '0' && p->s[p->i] <= '9') return NULL;
    } else if (p->s[p->i] >= '1' && p->s[p->i] <= '9') {
        while (p->i < p->n && p->s[p->i] >= '0' && p->s[p->i] <= '9') p->i++;
    } else {
        return NULL;
    }
    size_t int_end = p->i;
    int is_float = 0;
    if (p->i < p->n && p->s[p->i] == '.') {
        is_float = 1;
        p->i++;
        if (p->i >= p->n || p->s[p->i] < '0' || p->s[p->i] > '9') return NULL;
        while (p->i < p->n && p->s[p->i] >= '0' && p->s[p->i] <= '9') p->i++;
    }
    if (p->i < p->n && (p->s[p->i] == 'e' || p->s[p->i] == 'E')) {
        is_float = 1;
        p->i++;
        if (p->i < p->n && (p->s[p->i] == '+' || p->s[p->i] == '-')) p->i++;
        if (p->i >= p->n || p->s[p->i] < '0' || p->s[p->i] > '9') return NULL;
        while (p->i < p->n && p->s[p->i] >= '0' && p->s[p->i] <= '9') p->i++;
    }
    JsonValue *v = jv_new(is_float ? JSON_FLOAT : JSON_INT);
    if (is_float) {
        (void)start;
        v->number = 0.0;
        return v;
    }
    size_t ds = start + (neg ? 1 : 0);
    unsigned __int128 mag = 0;
    const unsigned __int128 umax = ~(unsigned __int128)0;
    int fits = 1;
    for (size_t k = ds; k < int_end; k++) {
        unsigned d = (unsigned)(p->s[k] - '0');
        if (fits) {
            if (mag > (umax - d) / 10) fits = 0;
            else mag = mag * 10 + d;
        }
    }
    v->neg = neg;
    v->fits = fits;
    v->mag = fits ? mag : 0;
    return v;
}
static JsonValue *parse_value(JParser *p) {
    jp_ws(p);
    if (p->i >= p->n) return NULL;
    unsigned char c = p->s[p->i];
    if (c == '{') return parse_object(p);
    if (c == '[') return parse_array(p);
    if (c == '"') {
        char *s = NULL;
        size_t sl = 0;
        if (!parse_string_raw(p, &s, &sl)) return NULL;
        JsonValue *v = jv_new(JSON_STRING);
        v->str = s;
        v->slen = sl;
        return v;
    }
    if (c == '-' || (c >= '0' && c <= '9')) return parse_number(p);
    if (p->i + 4 <= p->n && memcmp(p->s + p->i, "true", 4) == 0) {
        p->i += 4;
        JsonValue *v = jv_new(JSON_BOOL);
        v->boolean = 1;
        return v;
    }
    if (p->i + 5 <= p->n && memcmp(p->s + p->i, "false", 5) == 0) {
        p->i += 5;
        JsonValue *v = jv_new(JSON_BOOL);
        v->boolean = 0;
        return v;
    }
    if (p->i + 4 <= p->n && memcmp(p->s + p->i, "null", 4) == 0) {
        p->i += 4;
        return jv_new(JSON_NULL);
    }
    return NULL;
}
JsonValue *json_parse(const char *data, size_t len) {
    if (!utf8_valid_n((const unsigned char *)data, len)) return NULL;
    JParser p;
    p.s = (const unsigned char *)data;
    p.n = len;
    p.i = 0;
    p.depth = 0;
    JsonValue *v = parse_value(&p);
    if (!v) return NULL;
    jp_ws(&p);
    if (p.i != p.n) { json_free(v); return NULL; }
    return v;
}
JsonValue *json_object_get(const JsonValue *obj, const char *key) {
    if (!obj || obj->type != JSON_OBJECT) return NULL;
    size_t klen = strlen(key);
    for (size_t i = 0; i < obj->nkeys; i++) {
        if (obj->key_lens[i] == klen && memcmp(obj->keys[i], key, klen) == 0) return obj->values[i];
    }
    return NULL;
}
int json_object_has_exact_keys(const JsonValue *obj, const char * const *keys, size_t nkeys) {
    if (!obj || obj->type != JSON_OBJECT || obj->nkeys != nkeys) return 0;
    for (size_t i = 0; i < nkeys; i++) {
        if (!json_object_get(obj, keys[i])) return 0;
    }
    return 1;
}
