/* Minimal strict JSON parser for authority request bodies. */
#include "json.h"
#include "util.h"

#define JSON_MAX_DEPTH 32

typedef struct {
    const char *s;
    size_t len;
    size_t pos;
    int failed;
} Parser;

static void skip_ws(Parser *p)
{
    while (p->pos < p->len) {
        char c = p->s[p->pos];
        if (c == ' ' || c == '\t' || c == '\n' || c == '\r') p->pos++;
        else break;
    }
}

static JVal *new_val(JType type)
{
    JVal *v = (JVal *)xcalloc(1, sizeof(JVal));
    v->type = type;
    return v;
}

void json_free(JVal *v)
{
    if (!v) return;
    if (v->type == J_STR) {
        free(v->str);
    } else if (v->type == J_ARR) {
        for (size_t i = 0; i < v->nitems; i++) json_free(v->items[i]);
        free(v->items);
    } else if (v->type == J_OBJ) {
        for (size_t i = 0; i < v->npairs; i++) {
            free(v->keys[i]);
            json_free(v->vals[i]);
        }
        free(v->keys);
        free(v->key_lens);
        free(v->vals);
    }
    free(v);
}

static JVal *parse_value(Parser *p, int depth);

static int hex4(const char *s, unsigned *out)
{
    unsigned v = 0;
    for (int i = 0; i < 4; i++) {
        char c = s[i];
        v <<= 4;
        if (c >= '0' && c <= '9') v |= (unsigned)(c - '0');
        else if (c >= 'a' && c <= 'f') v |= (unsigned)(c - 'a' + 10);
        else if (c >= 'A' && c <= 'F') v |= (unsigned)(c - 'A' + 10);
        else return 0;
    }
    *out = v;
    return 1;
}

static void append_utf8(Buf *b, unsigned cp)
{
    if (cp < 0x80) {
        buf_putc(b, (char)cp);
    } else if (cp < 0x800) {
        buf_putc(b, (char)(0xC0 | (cp >> 6)));
        buf_putc(b, (char)(0x80 | (cp & 0x3F)));
    } else if (cp < 0x10000) {
        buf_putc(b, (char)(0xE0 | (cp >> 12)));
        buf_putc(b, (char)(0x80 | ((cp >> 6) & 0x3F)));
        buf_putc(b, (char)(0x80 | (cp & 0x3F)));
    } else {
        buf_putc(b, (char)(0xF0 | (cp >> 18)));
        buf_putc(b, (char)(0x80 | ((cp >> 12) & 0x3F)));
        buf_putc(b, (char)(0x80 | ((cp >> 6) & 0x3F)));
        buf_putc(b, (char)(0x80 | (cp & 0x3F)));
    }
}

static int parse_string_raw(Parser *p, char **out, size_t *out_len)
{
    Buf b;
    buf_init(&b);
    if (p->pos >= p->len || p->s[p->pos] != '"') return 0;
    p->pos++;
    while (p->pos < p->len) {
        unsigned char c = (unsigned char)p->s[p->pos++];
        if (c == '"') {
            *out_len = b.len;
            *out = b.data ? buf_detach(&b) : xstrdup("");
            return 1;
        }
        if (c < 0x20) {
            buf_free(&b);
            return 0;
        }
        if (c != '\\') {
            buf_putc(&b, (char)c);
            continue;
        }
        if (p->pos >= p->len) {
            buf_free(&b);
            return 0;
        }
        char e = p->s[p->pos++];
        switch (e) {
        case '"': buf_putc(&b, '"'); break;
        case '\\': buf_putc(&b, '\\'); break;
        case '/': buf_putc(&b, '/'); break;
        case 'b': buf_putc(&b, '\b'); break;
        case 'f': buf_putc(&b, '\f'); break;
        case 'n': buf_putc(&b, '\n'); break;
        case 'r': buf_putc(&b, '\r'); break;
        case 't': buf_putc(&b, '\t'); break;
        case 'u': {
            unsigned cp;
            if (p->pos + 4 > p->len || !hex4(p->s + p->pos, &cp)) {
                buf_free(&b);
                return 0;
            }
            p->pos += 4;
            if (cp >= 0xD800 && cp <= 0xDBFF) {
                unsigned low;
                if (p->pos + 6 > p->len || p->s[p->pos] != '\\' || p->s[p->pos + 1] != 'u' ||
                    !hex4(p->s + p->pos + 2, &low) || low < 0xDC00 || low > 0xDFFF) {
                    buf_free(&b);
                    return 0;
                }
                p->pos += 6;
                cp = 0x10000 + ((cp - 0xD800) << 10) + (low - 0xDC00);
            } else if (cp >= 0xDC00 && cp <= 0xDFFF) {
                buf_free(&b);
                return 0;
            }
            append_utf8(&b, cp);
            break;
        }
        default:
            buf_free(&b);
            return 0;
        }
    }
    buf_free(&b);
    return 0;
}

static JVal *parse_number(Parser *p)
{
    size_t start = p->pos;
    int is_float = 0;
    if (p->pos < p->len && p->s[p->pos] == '-') p->pos++;
    if (p->pos >= p->len || p->s[p->pos] < '0' || p->s[p->pos] > '9') return NULL;
    if (p->s[p->pos] == '0') {
        p->pos++;
    } else {
        while (p->pos < p->len && p->s[p->pos] >= '0' && p->s[p->pos] <= '9') p->pos++;
    }
    if (p->pos < p->len && p->s[p->pos] == '.') {
        is_float = 1;
        p->pos++;
        if (p->pos >= p->len || p->s[p->pos] < '0' || p->s[p->pos] > '9') return NULL;
        while (p->pos < p->len && p->s[p->pos] >= '0' && p->s[p->pos] <= '9') p->pos++;
    }
    if (p->pos < p->len && (p->s[p->pos] == 'e' || p->s[p->pos] == 'E')) {
        is_float = 1;
        p->pos++;
        if (p->pos < p->len && (p->s[p->pos] == '+' || p->s[p->pos] == '-')) p->pos++;
        if (p->pos >= p->len || p->s[p->pos] < '0' || p->s[p->pos] > '9') return NULL;
        while (p->pos < p->len && p->s[p->pos] >= '0' && p->s[p->pos] <= '9') p->pos++;
    }
    size_t n = p->pos - start;
    if (!is_float && n <= 20) {
        char tmp[32];
        if (n < sizeof(tmp)) {
            memcpy(tmp, p->s + start, n);
            tmp[n] = '\0';
            char *end = NULL;
            long long v = strtoll(tmp, &end, 10);
            if (end && *end == '\0') {
                JVal *jv = new_val(J_INT);
                jv->inum = v;
                return jv;
            }
        }
    }
    return new_val(J_FLOAT);
}

static JVal *parse_array(Parser *p, int depth)
{
    JVal *arr = new_val(J_ARR);
    size_t cap = 0;
    p->pos++; /* '[' */
    skip_ws(p);
    if (p->pos < p->len && p->s[p->pos] == ']') {
        p->pos++;
        return arr;
    }
    for (;;) {
        skip_ws(p);
        JVal *item = parse_value(p, depth + 1);
        if (!item) {
            json_free(arr);
            return NULL;
        }
        if (arr->nitems == cap) {
            cap = cap ? cap * 2 : 4;
            arr->items = (JVal **)xrealloc(arr->items, cap * sizeof(JVal *));
        }
        arr->items[arr->nitems++] = item;
        skip_ws(p);
        if (p->pos >= p->len) {
            json_free(arr);
            return NULL;
        }
        if (p->s[p->pos] == ',') {
            p->pos++;
            continue;
        }
        if (p->s[p->pos] == ']') {
            p->pos++;
            return arr;
        }
        json_free(arr);
        return NULL;
    }
}

static JVal *parse_object(Parser *p, int depth)
{
    JVal *obj = new_val(J_OBJ);
    size_t cap = 0;
    p->pos++; /* '{' */
    skip_ws(p);
    if (p->pos < p->len && p->s[p->pos] == '}') {
        p->pos++;
        return obj;
    }
    for (;;) {
        char *key = NULL;
        size_t klen = 0;
        skip_ws(p);
        if (!parse_string_raw(p, &key, &klen)) {
            json_free(obj);
            return NULL;
        }
        skip_ws(p);
        if (p->pos >= p->len || p->s[p->pos] != ':') {
            free(key);
            json_free(obj);
            return NULL;
        }
        p->pos++;
        skip_ws(p);
        JVal *val = parse_value(p, depth + 1);
        if (!val) {
            free(key);
            json_free(obj);
            return NULL;
        }
        for (size_t i = 0; i < obj->npairs; i++) {
            if (obj->key_lens[i] == klen && memcmp(obj->keys[i], key, klen) == 0) {
                /* duplicate keys are rejected */
                free(key);
                json_free(val);
                json_free(obj);
                return NULL;
            }
        }
        if (obj->npairs == cap) {
            cap = cap ? cap * 2 : 4;
            obj->keys = (char **)xrealloc(obj->keys, cap * sizeof(char *));
            obj->key_lens = (size_t *)xrealloc(obj->key_lens, cap * sizeof(size_t));
            obj->vals = (JVal **)xrealloc(obj->vals, cap * sizeof(JVal *));
        }
        obj->keys[obj->npairs] = key;
        obj->key_lens[obj->npairs] = klen;
        obj->vals[obj->npairs] = val;
        obj->npairs++;
        skip_ws(p);
        if (p->pos >= p->len) {
            json_free(obj);
            return NULL;
        }
        if (p->s[p->pos] == ',') {
            p->pos++;
            continue;
        }
        if (p->s[p->pos] == '}') {
            p->pos++;
            return obj;
        }
        json_free(obj);
        return NULL;
    }
}

static JVal *parse_value(Parser *p, int depth)
{
    if (depth > JSON_MAX_DEPTH) return NULL;
    skip_ws(p);
    if (p->pos >= p->len) return NULL;
    char c = p->s[p->pos];
    if (c == '{') return parse_object(p, depth);
    if (c == '[') return parse_array(p, depth);
    if (c == '"') {
        char *s = NULL;
        size_t n = 0;
        if (!parse_string_raw(p, &s, &n)) return NULL;
        JVal *v = new_val(J_STR);
        v->str = s;
        v->slen = n;
        return v;
    }
    if (c == 't' && p->pos + 4 <= p->len && memcmp(p->s + p->pos, "true", 4) == 0) {
        p->pos += 4;
        JVal *v = new_val(J_BOOL);
        v->boolean = 1;
        return v;
    }
    if (c == 'f' && p->pos + 5 <= p->len && memcmp(p->s + p->pos, "false", 5) == 0) {
        p->pos += 5;
        return new_val(J_BOOL);
    }
    if (c == 'n' && p->pos + 4 <= p->len && memcmp(p->s + p->pos, "null", 4) == 0) {
        p->pos += 4;
        return new_val(J_NULL);
    }
    if (c == '-' || (c >= '0' && c <= '9')) return parse_number(p);
    return NULL;
}

JVal *json_parse(const char *data, size_t len)
{
    Parser p;
    if (!data) return NULL;
    p.s = data;
    p.len = len;
    p.pos = 0;
    p.failed = 0;
    JVal *v = parse_value(&p, 0);
    if (!v) return NULL;
    skip_ws(&p);
    if (p.pos != p.len) {
        json_free(v);
        return NULL;
    }
    return v;
}

const JVal *json_get(const JVal *obj, const char *key)
{
    if (!obj || obj->type != J_OBJ) return NULL;
    size_t klen = strlen(key);
    for (size_t i = 0; i < obj->npairs; i++) {
        if (obj->key_lens[i] == klen && memcmp(obj->keys[i], key, klen) == 0) return obj->vals[i];
    }
    return NULL;
}

int json_str_eq(const JVal *v, const char *s)
{
    size_t n = strlen(s);
    if (!v || v->type != J_STR || v->slen != n) return 0;
    return memcmp(v->str, s, n) == 0;
}

static int key_allowed(const JVal *obj, size_t idx, const char *const *required, size_t nreq,
                       const char *const *optional, size_t nopt)
{
    const char *key = obj->keys[idx];
    size_t klen = obj->key_lens[idx];
    for (size_t i = 0; i < nreq; i++) {
        if (strlen(required[i]) == klen && memcmp(required[i], key, klen) == 0) return 1;
    }
    for (size_t i = 0; i < nopt; i++) {
        if (strlen(optional[i]) == klen && memcmp(optional[i], key, klen) == 0) return 1;
    }
    return 0;
}

int json_exact_keys(const JVal *obj, const char *const *required, size_t nreq,
                    const char *const *optional, size_t nopt)
{
    if (!obj || obj->type != J_OBJ) return 0;
    for (size_t i = 0; i < nreq; i++) {
        if (!json_get(obj, required[i])) return 0;
    }
    for (size_t i = 0; i < obj->npairs; i++) {
        if (!key_allowed(obj, i, required, nreq, optional, nopt)) return 0;
    }
    return 1;
}
