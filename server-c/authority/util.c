#include "util.h"
#include <bcrypt.h>
#include <stdarg.h>

#pragma comment(lib, "bcrypt.lib")

static void die_oom(void)
{
    fputs("error: out of memory\n", stderr);
    ExitProcess(3);
}

void *xmalloc(size_t n)
{
    void *p = malloc(n ? n : 1);
    if (!p) die_oom();
    return p;
}

void *xcalloc(size_t n, size_t size)
{
    void *p = calloc(n ? n : 1, size ? size : 1);
    if (!p) die_oom();
    return p;
}

void *xrealloc(void *p, size_t n)
{
    void *q = realloc(p, n ? n : 1);
    if (!q) die_oom();
    return q;
}

char *xstrdup(const char *s)
{
    size_t n = strlen(s);
    char *p = (char *)xmalloc(n + 1);
    memcpy(p, s, n + 1);
    return p;
}

char *xstrndup(const char *s, size_t n)
{
    char *p = (char *)xmalloc(n + 1);
    if (n) memcpy(p, s, n);
    p[n] = '\0';
    return p;
}

void buf_init(Buf *b)
{
    b->data = NULL;
    b->len = 0;
    b->cap = 0;
}

void buf_free(Buf *b)
{
    free(b->data);
    b->data = NULL;
    b->len = 0;
    b->cap = 0;
}

void buf_reserve(Buf *b, size_t extra)
{
    size_t need = b->len + extra + 1;
    if (need <= b->cap) return;
    size_t cap = b->cap ? b->cap : 64;
    while (cap < need) {
        if (cap > (size_t)-1 / 2) die_oom();
        cap *= 2;
    }
    b->data = (char *)xrealloc(b->data, cap);
    b->cap = cap;
}

void buf_append(Buf *b, const void *p, size_t n)
{
    buf_reserve(b, n);
    if (n) memcpy(b->data + b->len, p, n);
    b->len += n;
    b->data[b->len] = '\0';
}

void buf_puts(Buf *b, const char *s)
{
    buf_append(b, s, strlen(s));
}

void buf_putc(Buf *b, char c)
{
    buf_append(b, &c, 1);
}

void buf_printf(Buf *b, const char *fmt, ...)
{
    va_list ap;
    va_start(ap, fmt);
    va_list copy;
    va_copy(copy, ap);
    int need = vsnprintf(NULL, 0, fmt, copy);
    va_end(copy);
    if (need < 0) {
        va_end(ap);
        return;
    }
    buf_reserve(b, (size_t)need);
    vsnprintf(b->data + b->len, (size_t)need + 1, fmt, ap);
    b->len += (size_t)need;
    va_end(ap);
}

void buf_u64(Buf *b, uint64_t v)
{
    char tmp[32];
    int n = 0;
    if (v == 0) {
        buf_putc(b, '0');
        return;
    }
    while (v > 0 && n < (int)sizeof(tmp)) {
        tmp[n++] = (char)('0' + (v % 10));
        v /= 10;
    }
    while (n > 0) buf_putc(b, tmp[--n]);
}

void buf_i64(Buf *b, int64_t v)
{
    if (v < 0) {
        buf_putc(b, '-');
        buf_u64(b, (uint64_t)(-(v + 1)) + 1);
    } else {
        buf_u64(b, (uint64_t)v);
    }
}

void buf_json_str(Buf *b, const char *s, size_t n)
{
    static const char hex[] = "0123456789abcdef";
    buf_putc(b, '"');
    for (size_t i = 0; i < n; i++) {
        unsigned char c = (unsigned char)s[i];
        switch (c) {
        case '"': buf_puts(b, "\\\""); break;
        case '\\': buf_puts(b, "\\\\"); break;
        case '\b': buf_puts(b, "\\b"); break;
        case '\f': buf_puts(b, "\\f"); break;
        case '\n': buf_puts(b, "\\n"); break;
        case '\r': buf_puts(b, "\\r"); break;
        case '\t': buf_puts(b, "\\t"); break;
        default:
            if (c < 0x20) {
                char esc[7] = { '\\', 'u', '0', '0', hex[c >> 4], hex[c & 15], 0 };
                buf_puts(b, esc);
            } else {
                buf_putc(b, (char)c);
            }
        }
    }
    buf_putc(b, '"');
}

char *buf_detach(Buf *b)
{
    if (!b->data) buf_reserve(b, 0);
    char *p = b->data;
    b->data = NULL;
    b->len = 0;
    b->cap = 0;
    return p;
}

size_t utf8_count(const char *s, size_t len)
{
    size_t n = 0;
    for (size_t i = 0; i < len; i++) {
        if (((unsigned char)s[i] & 0xC0) != 0x80) n++;
    }
    return n;
}

int text_cp_ok(const char *s, size_t len, size_t low, size_t high)
{
    size_t count = 0;
    for (size_t i = 0; i < len; i++) {
        unsigned char c = (unsigned char)s[i];
        if (c < 0x20) return 0;
        if ((c & 0xC0) != 0x80) count++;
    }
    return count >= low && count <= high;
}

int text_has_control(const char *s, size_t len)
{
    for (size_t i = 0; i < len; i++) {
        unsigned char c = (unsigned char)s[i];
        if (c < 0x20 || c == 0x7f) return 1;
    }
    return 0;
}

void py_strip(const char *s, size_t len, size_t *out_start, size_t *out_len)
{
    size_t start = 0, end = len;
    while (start < end && (s[start] == ' ' || s[start] == '\t' || s[start] == '\n' ||
                           s[start] == '\r' || s[start] == '\v' || s[start] == '\f')) {
        start++;
    }
    while (end > start && (s[end - 1] == ' ' || s[end - 1] == '\t' || s[end - 1] == '\n' ||
                           s[end - 1] == '\r' || s[end - 1] == '\v' || s[end - 1] == '\f')) {
        end--;
    }
    *out_start = start;
    *out_len = end - start;
}

int ct_equal(const void *a, size_t alen, const void *b, size_t blen)
{
    const unsigned char *pa = (const unsigned char *)a;
    const unsigned char *pb = (const unsigned char *)b;
    unsigned char diff = 0;
    if (alen != blen) return 0;
    for (size_t i = 0; i < alen; i++) diff |= (unsigned char)(pa[i] ^ pb[i]);
    return diff == 0;
}

int bytes_contains(const char *hay, size_t hay_len, const char *needle, size_t needle_len)
{
    if (needle_len == 0) return 1;
    if (needle_len > hay_len) return 0;
    for (size_t i = 0; i + needle_len <= hay_len; i++) {
        if (memcmp(hay + i, needle, needle_len) == 0) return 1;
    }
    return 0;
}

void hex_lower(const unsigned char *in, size_t n, char *out)
{
    static const char hex[] = "0123456789abcdef";
    for (size_t i = 0; i < n; i++) {
        out[2 * i] = hex[in[i] >> 4];
        out[2 * i + 1] = hex[in[i] & 15];
    }
    out[2 * n] = '\0';
}

static const char B64URL[] = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";

size_t b64url_len(size_t n)
{
    size_t full = n / 3, rem = n % 3;
    return full * 4 + (rem == 0 ? 0 : rem + 1);
}

void b64url_encode(const unsigned char *in, size_t n, char *out)
{
    size_t o = 0, i = 0;
    while (i + 3 <= n) {
        unsigned v = ((unsigned)in[i] << 16) | ((unsigned)in[i + 1] << 8) | in[i + 2];
        out[o++] = B64URL[(v >> 18) & 63];
        out[o++] = B64URL[(v >> 12) & 63];
        out[o++] = B64URL[(v >> 6) & 63];
        out[o++] = B64URL[v & 63];
        i += 3;
    }
    if (n - i == 1) {
        unsigned v = (unsigned)in[i] << 16;
        out[o++] = B64URL[(v >> 18) & 63];
        out[o++] = B64URL[(v >> 12) & 63];
    } else if (n - i == 2) {
        unsigned v = ((unsigned)in[i] << 16) | ((unsigned)in[i + 1] << 8);
        out[o++] = B64URL[(v >> 18) & 63];
        out[o++] = B64URL[(v >> 12) & 63];
        out[o++] = B64URL[(v >> 6) & 63];
    }
    out[o] = '\0';
}

static int b64url_val(unsigned char c)
{
    if (c >= 'A' && c <= 'Z') return c - 'A';
    if (c >= 'a' && c <= 'z') return c - 'a' + 26;
    if (c >= '0' && c <= '9') return c - '0' + 52;
    if (c == '-') return 62;
    if (c == '_') return 63;
    return -1;
}

int b64url_decode(const char *s, size_t len, unsigned char *out, size_t cap, size_t *out_len)
{
    if (!s || len == 0 || (len % 4) == 1) return 0;
    size_t o = 0;
    unsigned acc = 0;
    int bits = 0;
    for (size_t i = 0; i < len; i++) {
        int v = b64url_val((unsigned char)s[i]);
        if (v < 0) return 0;
        acc = (acc << 6) | (unsigned)v;
        bits += 6;
        if (bits >= 8) {
            bits -= 8;
            if (o >= cap) return 0;
            out[o++] = (unsigned char)((acc >> bits) & 0xff);
        }
    }
    if (bits > 0 && ((acc & ((1u << bits) - 1)) != 0)) return 0; /* non-canonical trailing bits */
    /* canonical form check: re-encode must match exactly */
    {
        size_t need = b64url_len(o);
        if (need != len) return 0;
        char *tmp = (char *)xmalloc(need + 1);
        b64url_encode(out, o, tmp);
        int same = memcmp(tmp, s, len) == 0;
        free(tmp);
        if (!same) return 0;
    }
    *out_len = o;
    return 1;
}

static int hash_parts(LPCWSTR alg, const void *p1, size_t n1, const void *p2, size_t n2,
                      const void *p3, size_t n3, unsigned char *out, ULONG outlen)
{
    BCRYPT_ALG_HANDLE hAlg = NULL;
    BCRYPT_HASH_HANDLE hHash = NULL;
    int ok = 0;
    if (BCryptOpenAlgorithmProvider(&hAlg, alg, NULL, 0) != 0) return 0;
    if (BCryptCreateHash(hAlg, &hHash, NULL, 0, NULL, 0, 0) != 0) goto done;
    const void *parts[3] = { p1, p2, p3 };
    size_t lens[3] = { n1, n2, n3 };
    for (int i = 0; i < 3; i++) {
        if (parts[i] && lens[i] > 0) {
            if (BCryptHashData(hHash, (PUCHAR)parts[i], (ULONG)lens[i], 0) != 0) goto done;
        }
    }
    if (BCryptFinishHash(hHash, out, outlen, 0) != 0) goto done;
    ok = 1;
done:
    if (hHash) BCryptDestroyHash(hHash);
    if (hAlg) BCryptCloseAlgorithmProvider(hAlg, 0);
    return ok;
}

int sha256_parts(const void *p1, size_t n1, const void *p2, size_t n2, const void *p3, size_t n3,
                 unsigned char out[32])
{
    return hash_parts(BCRYPT_SHA256_ALGORITHM, p1, n1, p2, n2, p3, n3, out, 32);
}

int sha512_parts(const void *p1, size_t n1, const void *p2, size_t n2, const void *p3, size_t n3,
                 unsigned char out[64])
{
    return hash_parts(BCRYPT_SHA512_ALGORITHM, p1, n1, p2, n2, p3, n3, out, 64);
}

void random_bytes(unsigned char *out, size_t n)
{
    if (n == 0) return;
    if (BCryptGenRandom(NULL, out, (ULONG)n, BCRYPT_USE_SYSTEM_PREFERRED_RNG) != 0) {
        fputs("error: system random number generator failed\n", stderr);
        ExitProcess(3);
    }
}

char *wide_to_utf8(const wchar_t *s)
{
    int need = WideCharToMultiByte(CP_UTF8, 0, s, -1, NULL, 0, NULL, NULL);
    if (need <= 0) return xstrdup("");
    char *out = (char *)xmalloc((size_t)need);
    WideCharToMultiByte(CP_UTF8, 0, s, -1, out, need, NULL, NULL);
    return out;
}
