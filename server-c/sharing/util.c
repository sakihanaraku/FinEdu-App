#include "util.h"
#include "crypto.h"

#include <stdarg.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

/* ---------- memory ---------- */
void *xmalloc(size_t n) {
    void *p = malloc(n ? n : 1);
    if (!p) { fputs("error: out of memory\n", stderr); exit(1); }
    return p;
}
void *xcalloc(size_t n, size_t size) {
    void *p = calloc(n ? n : 1, size ? size : 1);
    if (!p) { fputs("error: out of memory\n", stderr); exit(1); }
    return p;
}
void *xrealloc(void *p, size_t n) {
    void *q = realloc(p, n ? n : 1);
    if (!q) { fputs("error: out of memory\n", stderr); exit(1); }
    return q;
}
char *xstrdup(const char *s) { return xstrndup(s, strlen(s)); }
char *xstrndup(const char *s, size_t n) {
    char *r = xmalloc(n + 1);
    memcpy(r, s, n);
    r[n] = 0;
    return r;
}
wchar_t *xwcsdup(const wchar_t *s) {
    size_t n = wcslen(s);
    wchar_t *r = xmalloc((n + 1) * sizeof(wchar_t));
    memcpy(r, s, (n + 1) * sizeof(wchar_t));
    return r;
}

/* ---------- StrBuf ---------- */
void sb_init(StrBuf *sb) { sb->data = NULL; sb->len = 0; sb->cap = 0; }
void sb_free(StrBuf *sb) { free(sb->data); sb->data = NULL; sb->len = 0; sb->cap = 0; }
void sb_clear(StrBuf *sb) { sb->len = 0; if (sb->data) sb->data[0] = 0; }
void sb_reserve(StrBuf *sb, size_t extra) {
    if (sb->len + extra + 1 <= sb->cap) return;
    size_t cap = sb->cap ? sb->cap : 64;
    while (cap < sb->len + extra + 1) cap *= 2;
    sb->data = xrealloc(sb->data, cap);
    sb->cap = cap;
}
void sb_append(StrBuf *sb, const void *data, size_t len) {
    if (!len) { sb_reserve(sb, 0); sb->data[sb->len] = 0; return; }
    sb_reserve(sb, len);
    memcpy(sb->data + sb->len, data, len);
    sb->len += len;
    sb->data[sb->len] = 0;
}
void sb_append_cstr(StrBuf *sb, const char *s) { sb_append(sb, s, strlen(s)); }
void sb_append_char(StrBuf *sb, char c) { sb_append(sb, &c, 1); }
void sb_appendf(StrBuf *sb, const char *fmt, ...) {
    char tmp[256];
    va_list ap;
    va_start(ap, fmt);
    int n = vsnprintf(tmp, sizeof(tmp), fmt, ap);
    va_end(ap);
    if (n < 0) return;
    if ((size_t)n < sizeof(tmp)) { sb_append(sb, tmp, (size_t)n); return; }
    char *big = xmalloc((size_t)n + 1);
    va_start(ap, fmt);
    vsnprintf(big, (size_t)n + 1, fmt, ap);
    va_end(ap);
    sb_append(sb, big, (size_t)n);
    free(big);
}
void sb_append_u64(StrBuf *sb, uint64_t v) {
    char tmp[32];
    int n = 0;
    if (v == 0) tmp[n++] = '0';
    while (v > 0) { tmp[n++] = (char)('0' + (int)(v % 10)); v /= 10; }
    while (n-- > 0) sb_append_char(sb, tmp[n]);
}
void sb_append_u128(StrBuf *sb, unsigned __int128 v) {
    char tmp[48];
    int n = 0;
    if (v == 0) tmp[n++] = '0';
    while (v > 0) { tmp[n++] = (char)('0' + (int)(v % 10)); v /= 10; }
    while (n-- > 0) sb_append_char(sb, tmp[n]);
}
char *sb_detach(StrBuf *sb) {
    char *r;
    if (!sb->data) { r = xstrdup(""); }
    else r = sb->data;
    sb->data = NULL; sb->len = 0; sb->cap = 0;
    return r;
}

/* ---------- UTF-8 / UTF-16 ---------- */
int utf8_valid_n(const unsigned char *s, size_t n) {
    size_t i = 0;
    while (i < n) {
        unsigned char c = s[i];
        if (c < 0x80) { i++; continue; }
        if (c >= 0xC2 && c <= 0xDF) {
            if (i + 1 >= n || (s[i + 1] & 0xC0) != 0x80) return 0;
            i += 2;
        } else if (c == 0xE0) {
            if (i + 2 >= n || s[i + 1] < 0xA0 || s[i + 1] > 0xBF || (s[i + 2] & 0xC0) != 0x80) return 0;
            i += 3;
        } else if ((c >= 0xE1 && c <= 0xEC) || (c >= 0xEE && c <= 0xEF)) {
            if (i + 2 >= n || (s[i + 1] & 0xC0) != 0x80 || (s[i + 2] & 0xC0) != 0x80) return 0;
            i += 3;
        } else if (c == 0xED) {
            if (i + 2 >= n || s[i + 1] < 0x80 || s[i + 1] > 0x9F || (s[i + 2] & 0xC0) != 0x80) return 0;
            i += 3;
        } else if (c == 0xF0) {
            if (i + 3 >= n || s[i + 1] < 0x90 || s[i + 1] > 0xBF ||
                (s[i + 2] & 0xC0) != 0x80 || (s[i + 3] & 0xC0) != 0x80) return 0;
            i += 4;
        } else if (c >= 0xF1 && c <= 0xF3) {
            if (i + 3 >= n || (s[i + 1] & 0xC0) != 0x80 ||
                (s[i + 2] & 0xC0) != 0x80 || (s[i + 3] & 0xC0) != 0x80) return 0;
            i += 4;
        } else if (c == 0xF4) {
            if (i + 3 >= n || s[i + 1] < 0x80 || s[i + 1] > 0x8F ||
                (s[i + 2] & 0xC0) != 0x80 || (s[i + 3] & 0xC0) != 0x80) return 0;
            i += 4;
        } else {
            return 0;
        }
    }
    return 1;
}
int utf8_decode_one(const unsigned char *s, size_t n, size_t *i, uint32_t *cp) {
    size_t p = *i;
    if (p >= n) return 0;
    unsigned char c = s[p];
    if (c < 0x80) { *cp = c; *i = p + 1; return 1; }
    if (c >= 0xC2 && c <= 0xDF) {
        if (p + 1 >= n) return 0;
        *cp = ((uint32_t)(c & 0x1F) << 6) | (s[p + 1] & 0x3F);
        *i = p + 2; return 1;
    }
    if (c >= 0xE0 && c <= 0xEF) {
        if (p + 2 >= n) return 0;
        *cp = ((uint32_t)(c & 0x0F) << 12) | ((uint32_t)(s[p + 1] & 0x3F) << 6) | (s[p + 2] & 0x3F);
        *i = p + 3; return 1;
    }
    if (c >= 0xF0 && c <= 0xF4) {
        if (p + 3 >= n) return 0;
        *cp = ((uint32_t)(c & 0x07) << 18) | ((uint32_t)(s[p + 1] & 0x3F) << 12) |
              ((uint32_t)(s[p + 2] & 0x3F) << 6) | (s[p + 3] & 0x3F);
        *i = p + 4; return 1;
    }
    return 0;
}
void sb_append_cp(StrBuf *sb, uint32_t cp) {
    if (cp < 0x80) {
        sb_append_char(sb, (char)cp);
    } else if (cp < 0x800) {
        char b[2] = { (char)(0xC0 | (cp >> 6)), (char)(0x80 | (cp & 0x3F)) };
        sb_append(sb, b, 2);
    } else if (cp < 0x10000) {
        char b[3] = { (char)(0xE0 | (cp >> 12)), (char)(0x80 | ((cp >> 6) & 0x3F)), (char)(0x80 | (cp & 0x3F)) };
        sb_append(sb, b, 3);
    } else {
        char b[4] = { (char)(0xF0 | (cp >> 18)), (char)(0x80 | ((cp >> 12) & 0x3F)),
                      (char)(0x80 | ((cp >> 6) & 0x3F)), (char)(0x80 | (cp & 0x3F)) };
        sb_append(sb, b, 4);
    }
}
wchar_t *utf8_to_wide_n(const char *s, size_t len) {
    if (len > 0x7fffffffU) return NULL;
    int need = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, s, (int)len, NULL, 0);
    if (need <= 0) return NULL;
    wchar_t *out = xmalloc(((size_t)need + 1) * sizeof(wchar_t));
    int got = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, s, (int)len, out, need);
    if (got <= 0) { free(out); return NULL; }
    out[got] = 0;
    return out;
}
wchar_t *utf8_to_wide(const char *s) { return utf8_to_wide_n(s, strlen(s)); }
char *wide_to_utf8_n(const wchar_t *s, size_t len) {
    if (len > 0x7fffffffU) return NULL;
    int need = WideCharToMultiByte(CP_UTF8, 0, s, (int)len, NULL, 0, NULL, NULL);
    if (need < 0) return NULL;
    char *out = xmalloc((size_t)need + 1);
    if (need > 0) {
        int got = WideCharToMultiByte(CP_UTF8, 0, s, (int)len, out, need, NULL, NULL);
        if (got < 0) { free(out); return NULL; }
        out[got] = 0;
    } else out[0] = 0;
    return out;
}
char *wide_to_utf8(const wchar_t *s) { return wide_to_utf8_n(s, wcslen(s)); }

char *utf8_sanitize(const unsigned char *raw, size_t len, size_t *out_len) {
    StrBuf sb;
    sb_init(&sb);
    size_t i = 0;
    while (i < len) {
        unsigned char c = raw[i];
        if (c < 0x80) {
            sb_append_char(&sb, (char)c);
            i++;
            continue;
        }
        size_t need;
        if (c >= 0xC2 && c <= 0xDF) need = 2;
        else if (c >= 0xE0 && c <= 0xEF) need = 3;
        else if (c >= 0xF0 && c <= 0xF4) need = 4;
        else { sb_append_cp(&sb, 0xFFFD); i++; continue; }
        if (i + need <= len && utf8_valid_n(raw + i, need)) {
            sb_append(&sb, raw + i, need);
            i += need;
        } else {
            sb_append_cp(&sb, 0xFFFD);
            i++;
        }
    }
    sb_reserve(&sb, 0);
    sb.data[sb.len] = 0;
    if (out_len) *out_len = sb.len;
    return sb_detach(&sb);
}

size_t utf8_units_n(const char *s, size_t len) {
    size_t i = 0, units = 0;
    const unsigned char *u = (const unsigned char *)s;
    while (i < len) {
        size_t p = i;
        uint32_t cp = 0;
        if (!utf8_decode_one(u, len, &i, &cp)) { i = p + 1; units += 1; continue; }
        units += (cp > 0xFFFF) ? 2 : 1;
    }
    return units;
}
int py_is_space_cp(uint32_t cp) {
    if (cp == 0x20 || (cp >= 0x09 && cp <= 0x0D) || (cp >= 0x1C && cp <= 0x1F)) return 1;
    if (cp == 0x85 || cp == 0xA0 || cp == 0x1680) return 1;
    if (cp >= 0x2000 && cp <= 0x200A) return 1;
    if (cp == 0x2028 || cp == 0x2029 || cp == 0x202F || cp == 0x205F || cp == 0x3000) return 1;
    return 0;
}
void py_strip_range(const char *s, size_t len, size_t *out_start, size_t *out_end) {
    const unsigned char *u = (const unsigned char *)s;
    size_t start = 0, end = len;
    while (start < len) {
        size_t p = start;
        uint32_t cp = 0;
        if (!utf8_decode_one(u, len, &start, &cp)) break;
        if (!py_is_space_cp(cp)) { start = p; break; }
    }
    while (end > start) {
        /* find start of last code point */
        size_t p = end - 1;
        while (p > start && (u[p] & 0xC0) == 0x80) p--;
        uint32_t cp = 0;
        size_t j = p;
        if (!utf8_decode_one(u, end, &j, &cp)) break;
        if (!py_is_space_cp(cp)) break;
        end = p;
    }
    *out_start = start;
    *out_end = end;
}
char *utf8_fold_n(const char *s, size_t len, size_t *out_len) {
    /* Convert to UTF-16, apply invariant lowercase mapping, convert back. */
    wchar_t *w = utf8_to_wide_n(s, len);
    if (!w) {
        char *r = xstrndup(s, len);
        if (out_len) *out_len = len;
        return r;
    }
    int wl = (int)wcslen(w);
    if (wl == 0) {
        free(w);
        char *r = xstrdup("");
        if (out_len) *out_len = 0;
        return r;
    }
    int cap = wl * 3 + 16;
    wchar_t *out = xmalloc((size_t)cap * sizeof(wchar_t));
    int got = LCMapStringEx(LOCALE_NAME_INVARIANT, LCMAP_LOWERCASE, w, wl, out, cap, NULL, NULL, 0);
    if (got <= 0) {
        memcpy(out, w, ((size_t)wl + 1) * sizeof(wchar_t));
        got = wl;
    }
    size_t blen = 0;
    char *r = wide_to_utf8_n(out, (size_t)got);
    if (!r) r = xstrdup("");
    blen = strlen(r);
    free(w);
    free(out);
    if (out_len) *out_len = blen;
    return r;
}
int bytes_contains(const char *hay, size_t hay_len, const char *needle, size_t needle_len) {
    if (needle_len == 0) return 1;
    if (needle_len > hay_len) return 0;
    for (size_t i = 0; i + needle_len <= hay_len; i++) {
        if (hay[i] == needle[0] && memcmp(hay + i, needle, needle_len) == 0) return 1;
    }
    return 0;
}

/* ---------- contract validators ---------- */
int mem_equal(const void *a, size_t alen, const void *b, size_t blen) {
    return alen == blen && (alen == 0 || memcmp(a, b, alen) == 0);
}
int ct_equal_bytes(const void *a, size_t alen, const void *b, size_t blen) {
    unsigned char diff = 0;
    size_t n = alen > blen ? alen : blen;
    const unsigned char *pa = (const unsigned char *)a;
    const unsigned char *pb = (const unsigned char *)b;
    for (size_t i = 0; i < n; i++) {
        unsigned char ca = i < alen ? pa[i] : 0;
        unsigned char cb = i < blen ? pb[i] : 0;
        diff |= (unsigned char)(ca ^ cb);
    }
    return diff == 0;
}
int id_pattern_ok_n(const char *s, size_t len) {
    if (len < 1 || len > 80) return 0;
    for (size_t i = 0; i < len; i++) {
        unsigned char c = (unsigned char)s[i];
        if (!((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_' || c == '-'))
            return 0;
    }
    return 1;
}
int username_pattern_ok_n(const char *s, size_t len) {
    const unsigned char *u = (const unsigned char *)s;
    size_t i = 0, count = 0;
    while (i < len) {
        size_t p = i;
        uint32_t cp = 0;
        if (!utf8_decode_one(u, len, &i, &cp)) { i = p + 1; return 0; }
        count++;
        if (count > 32) return 0;
        if (cp < 0x80) {
            char c = (char)cp;
            if (!((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_' || c == '-'))
                return 0;
        } else {
            /* Approximate Python \w: non-ASCII characters that are not whitespace/controls. */
            if (py_is_space_cp(cp) || cp < 0xA0) return 0;
        }
    }
    return count >= 1;
}
const char *role_for_username_n(const char *s, size_t len) {
    if (!username_pattern_ok_n(s, len)) return NULL;
    if (len == 7 && memcmp(s, "teacher", 7) == 0) return "teacher";
    return "student";
}
int is_sha256_hex_n(const char *s, size_t len, int lower_only) {
    if (len != 64) return 0;
    for (size_t i = 0; i < 64; i++) {
        char c = s[i];
        if (c >= '0' && c <= '9') continue;
        if (!lower_only && c >= 'A' && c <= 'F') continue;
        if (c >= 'a' && c <= 'f') continue;
        return 0;
    }
    return 1;
}
void ascii_lower_copy(const char *in, size_t len, char *out) {
    for (size_t i = 0; i < len; i++) {
        char c = in[i];
        if (c >= 'A' && c <= 'Z') c = (char)(c + 32);
        out[i] = c;
    }
    out[len] = 0;
}
static int is_cf_cp(uint32_t cp) {
    if (cp == 0x00AD) return 1;
    if (cp >= 0x0600 && cp <= 0x0605) return 1;
    if (cp == 0x061C || cp == 0x06DD || cp == 0x070F || cp == 0x08E2) return 1;
    if (cp >= 0x0890 && cp <= 0x0891) return 1;
    if (cp == 0x180E) return 1;
    if (cp >= 0x200B && cp <= 0x200F) return 1;
    if (cp >= 0x202A && cp <= 0x202E) return 1;
    if (cp >= 0x2060 && cp <= 0x2064) return 1;
    if (cp >= 0x2066 && cp <= 0x206F) return 1;
    if (cp == 0xFEFF) return 1;
    if (cp >= 0xFFF9 && cp <= 0xFFFB) return 1;
    if (cp == 0x110BD || cp == 0x110CD) return 1;
    if (cp >= 0x13430 && cp <= 0x1343F) return 1;
    if (cp >= 0x1BCA0 && cp <= 0x1BCA3) return 1;
    if (cp >= 0x1D173 && cp <= 0x1D17A) return 1;
    if (cp == 0xE0001) return 1;
    if (cp >= 0xE0020 && cp <= 0xE007F) return 1;
    return 0;
}
static const char *RESERVED_NAMES[] = {
    "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
    "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
    "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    "COM\xC2\xB9", "COM\xC2\xB2", "COM\xC2\xB3",
    "LPT\xC2\xB9", "LPT\xC2\xB2", "LPT\xC2\xB3",
    NULL
};
static int reserved_name_check(const uint32_t *cps, size_t n) {
    /* cps has already been ASCII-uppercased; compare against reserved names (UTF-8). */
    StrBuf sb;
    sb_init(&sb);
    for (size_t i = 0; i < n; i++) sb_append_cp(&sb, cps[i]);
    int hit = 0;
    for (int i = 0; RESERVED_NAMES[i]; i++) {
        if (strlen(RESERVED_NAMES[i]) == sb.len && memcmp(RESERVED_NAMES[i], sb.data, sb.len) == 0) { hit = 1; break; }
    }
    sb_free(&sb);
    return hit;
}
int valid_file_name_n(const char *name, size_t len) {
    if (len == 0) return 0;
    size_t units = utf8_units_n(name, len);
    if (units < 1 || units > 180) return 0;
    /* decode into code points */
    size_t cap = len + 1;
    uint32_t *cps = xmalloc(cap * sizeof(uint32_t));
    size_t n = 0;
    const unsigned char *u = (const unsigned char *)name;
    size_t i = 0;
    while (i < len) {
        size_t p = i;
        uint32_t cp = 0;
        if (!utf8_decode_one(u, len, &i, &cp)) { free(cps); return 0; }
        (void)p;
        cps[n++] = cp;
    }
    int ok = 1;
    if (n == 0) ok = 0;
    if (ok) {
        if (n == 1 && cps[0] == '.') ok = 0;
        if (n == 2 && cps[0] == '.' && cps[1] == '.') ok = 0;
        uint32_t last = cps[n - 1];
        if (last == ' ' || last == '.') ok = 0;
    }
    for (size_t k = 0; ok && k < n; k++) {
        uint32_t cp = cps[k];
        if (cp == '<' || cp == '>' || cp == ':' || cp == '"' || cp == '/' || cp == '\\' ||
            cp == '|' || cp == '?' || cp == '*') { ok = 0; break; }
        if (cp < 32 || cp == 127) { ok = 0; break; }
        if (is_cf_cp(cp)) { ok = 0; break; }
    }
    long dot = -1;
    if (ok) {
        for (size_t k = 0; k < n; k++) if (cps[k] == '.') dot = (long)k;
        if (dot <= 0 || (size_t)dot == n - 1) ok = 0;
    }
    if (ok) {
        /* base.strip(' .') non-empty */
        int base_nonempty = 0;
        for (long k = 0; k < dot; k++) {
            if (cps[k] != ' ' && cps[k] != '.') { base_nonempty = 1; break; }
        }
        if (!base_nonempty) ok = 0;
    }
    if (ok) {
        size_t first_dot = n;
        for (size_t k = 0; k < n; k++) if (cps[k] == '.') { first_dot = k; break; }
        size_t dev_len = first_dot;
        while (dev_len > 0 && cps[dev_len - 1] == ' ') dev_len--;
        for (size_t k = 0; k < dev_len; k++) {
            if (cps[k] >= 'a' && cps[k] <= 'z') cps[k] = cps[k] - 32;
        }
        if (reserved_name_check(cps, dev_len)) ok = 0;
    }
    free(cps);
    return ok;
}
int kind_extension_ok_n(const char *kind, const char *name, size_t len) {
    long dot = -1;
    for (size_t k = 0; k < len; k++) if (name[k] == '.') dot = (long)k;
    if (dot <= 0) return 0;
    size_t ext_len = len - (size_t)dot;
    if (ext_len > 16) return 0;
    char ext[20];
    ascii_lower_copy(name + dot, ext_len, ext);
    int is_md = (strcmp(ext, ".md") == 0);
    if (strcmp(kind, "skill") == 0) return is_md;
    if (strcmp(kind, "document") != 0) return 0;
    return is_md || strcmp(ext, ".pdf") == 0 || strcmp(ext, ".docx") == 0 ||
           strcmp(ext, ".pptx") == 0 || strcmp(ext, ".xlsx") == 0 || strcmp(ext, ".txt") == 0;
}
int valid_text_bytes(const unsigned char *data, size_t len) {
    for (size_t i = 0; i < len; i++) if (data[i] == 0) return 0;
    size_t start = 0;
    if (len >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF) start = 3;
    return utf8_valid_n(data + start, len - start);
}
int valid_pdf_bytes(const unsigned char *data, size_t len) {
    if (len < 5 || memcmp(data, "%PDF-", 5) != 0) return 0;
    size_t start = len > 4096 ? len - 4096 : 0;
    for (size_t i = start; i + 5 <= len; i++) {
        if (data[i] == '%' && data[i + 1] == '%' && data[i + 2] == 'E' && data[i + 3] == 'O' && data[i + 4] == 'F')
            return 1;
    }
    return 0;
}
static unsigned rd16(const unsigned char *p) { return (unsigned)p[0] | ((unsigned)p[1] << 8); }
static uint32_t rd32(const unsigned char *p) {
    return (uint32_t)p[0] | ((uint32_t)p[1] << 8) | ((uint32_t)p[2] << 16) | ((uint32_t)p[3] << 24);
}
int valid_office_bytes(const char *ext, const unsigned char *data, size_t len) {
    const char *required = NULL;
    if (strcmp(ext, ".docx") == 0) required = "word/document.xml";
    else if (strcmp(ext, ".pptx") == 0) required = "ppt/presentation.xml";
    else if (strcmp(ext, ".xlsx") == 0) required = "xl/workbook.xml";
    else return 0;
    if (len < 22) return 0;
    size_t min_off = len > 65557 ? len - 65557 : 0;
    long eocd = -1;
    for (size_t pos = len - 22 + 1; pos-- > min_off; ) {
        if (data[pos] == 0x50 && data[pos + 1] == 0x4B && data[pos + 2] == 0x05 && data[pos + 3] == 0x06) {
            unsigned comment_len = rd16(data + pos + 20);
            if (pos + 22 + comment_len == len) { eocd = (long)pos; break; }
        }
        if (pos == min_off) break;
    }
    if (eocd < 0) return 0;
    const unsigned char *e = data + eocd;
    unsigned disk_no = rd16(e + 4);
    unsigned cd_disk = rd16(e + 6);
    unsigned entries_disk = rd16(e + 8);
    unsigned entries_total = rd16(e + 10);
    uint32_t cd_size = rd32(e + 12);
    uint32_t cd_offset = rd32(e + 16);
    if (disk_no != 0 || cd_disk != 0) return 0;
    if (entries_disk != entries_total) return 0;
    if (entries_total == 0xFFFF || cd_size == 0xFFFFFFFFU || cd_offset == 0xFFFFFFFFU) return 0; /* zip64 unsupported */
    if (entries_total > 4096) return 0;
    if ((uint64_t)cd_offset + (uint64_t)cd_size > (uint64_t)eocd) return 0;
    size_t pos = cd_offset;
    uint64_t total_uncompressed = 0;
    int has_ct = 0, has_req = 0;
    for (unsigned idx = 0; idx < entries_total; idx++) {
        if (pos + 46 > (size_t)eocd) return 0;
        const unsigned char *h = data + pos;
        if (!(h[0] == 0x50 && h[1] == 0x4B && h[2] == 0x01 && h[3] == 0x02)) return 0;
        unsigned flags = rd16(h + 8);
        uint32_t uncomp = rd32(h + 24);
        unsigned name_len = rd16(h + 28);
        unsigned extra_len = rd16(h + 30);
        unsigned comment_len = rd16(h + 32);
        if (flags & 0x1) return 0;
        if (pos + 46 + (size_t)name_len + extra_len + comment_len > (size_t)eocd) return 0;
        const unsigned char *name = h + 46;
        if (name_len == 0) return 0;
        if (name[0] == '/') return 0;
        for (unsigned k = 0; k < name_len; k++) {
            if (name[k] == 0 || name[k] == '\\') return 0;
        }
        /* reject any ".." path segment */
        {
            unsigned seg_start = 0;
            for (unsigned k = 0; k <= name_len; k++) {
                if (k == name_len || name[k] == '/') {
                    if (k - seg_start == 2 && name[seg_start] == '.' && name[seg_start + 1] == '.') return 0;
                    seg_start = k + 1;
                }
            }
        }
        total_uncompressed += uncomp;
        if (total_uncompressed > 256ULL * 1024ULL * 1024ULL) return 0;
        if (name_len == strlen("[Content_Types].xml") && memcmp(name, "[Content_Types].xml", name_len) == 0) has_ct = 1;
        if (name_len == strlen(required) && memcmp(name, required, name_len) == 0) has_req = 1;
        pos += 46 + (size_t)name_len + extra_len + comment_len;
    }
    return has_ct && has_req;
}
int valid_content(const char *kind, const char *file_name, const unsigned char *data, size_t len) {
    long dot = -1;
    size_t flen = strlen(file_name);
    for (size_t k = 0; k < flen; k++) if (file_name[k] == '.') dot = (long)k;
    if (dot <= 0) return 0;
    size_t ext_len = flen - (size_t)dot;
    if (ext_len > 16) return 0;
    char ext[20];
    ascii_lower_copy(file_name + dot, ext_len, ext);
    if (strcmp(kind, "skill") == 0)
        return strcmp(ext, ".md") == 0 && valid_text_bytes(data, len);
    if (strcmp(kind, "document") != 0) return 0;
    if (strcmp(ext, ".md") == 0 || strcmp(ext, ".txt") == 0) return valid_text_bytes(data, len);
    if (strcmp(ext, ".pdf") == 0) return valid_pdf_bytes(data, len);
    if (strcmp(ext, ".docx") == 0 || strcmp(ext, ".pptx") == 0 || strcmp(ext, ".xlsx") == 0)
        return valid_office_bytes(ext, data, len);
    return 0;
}

/* ---------- JSON string escaping (Python ensure_ascii=False) ---------- */
void sb_append_json_string(StrBuf *sb, const char *s, size_t len) {
    sb_append_char(sb, '"');
    for (size_t i = 0; i < len; i++) {
        unsigned char c = (unsigned char)s[i];
        switch (c) {
            case '"': sb_append(sb, "\\\"", 2); break;
            case '\\': sb_append(sb, "\\\\", 2); break;
            case 0x08: sb_append(sb, "\\b", 2); break;
            case 0x0C: sb_append(sb, "\\f", 2); break;
            case 0x0A: sb_append(sb, "\\n", 2); break;
            case 0x0D: sb_append(sb, "\\r", 2); break;
            case 0x09: sb_append(sb, "\\t", 2); break;
            default:
                if (c < 0x20) {
                    char buf[8];
                    snprintf(buf, sizeof(buf), "\\u%04x", (unsigned)c);
                    sb_append(sb, buf, 6);
                } else {
                    sb_append_char(sb, (char)c);
                }
        }
    }
    sb_append_char(sb, '"');
}

/* ---------- time ---------- */
int format_time_ns(unsigned __int128 ns, char out[32]) {
    if (ns > FINEDU_MAX_VALID_NS) return 0;
    uint64_t secs = (uint64_t)(ns / (unsigned __int128)1000000000ULL);
    uint64_t frac = (uint64_t)(ns % (unsigned __int128)1000000000ULL);
    uint64_t micro = frac / 1000ULL;
    uint64_t days = secs / 86400ULL;
    uint64_t rem = secs % 86400ULL;
    unsigned hour = (unsigned)(rem / 3600ULL);
    unsigned minute = (unsigned)((rem % 3600ULL) / 60ULL);
    unsigned second = (unsigned)(rem % 60ULL);
    /* Howard Hinnant civil_from_days */
    int64_t z = (int64_t)days + 719468;
    int64_t era = (z >= 0 ? z : z - 146096) / 146097;
    unsigned doe = (unsigned)(z - era * 146097);
    unsigned yoe = (doe - doe / 1460 + doe / 36524 - doe / 146096) / 365;
    int64_t y = (int64_t)yoe + era * 400;
    unsigned doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
    unsigned mp = (5 * doy + 2) / 153;
    unsigned d = doy - (153 * mp + 2) / 5 + 1;
    unsigned m = mp < 10 ? mp + 3 : mp - 9;
    y += (m <= 2);
    char tmp[64];
    snprintf(tmp, sizeof(tmp), "%04lld-%02u-%02uT%02u:%02u:%02u.%06lluZ",
             (long long)y, m, d, hour, minute, second, (unsigned long long)micro);
    strncpy(out, tmp, 31);
    out[31] = 0;
    return 1;
}
int can_sort_later_ns(unsigned __int128 ns) {
    return ns <= FINEDU_MAX_SORTABLE_NS;
}
uint64_t now_unix_ns_precise(void) {
    FILETIME ft;
    GetSystemTimePreciseAsFileTime(&ft);
    uint64_t v = ((uint64_t)ft.dwHighDateTime << 32) | (uint64_t)ft.dwLowDateTime;
    uint64_t unix100 = v - 116444736000000000ULL;
    return unix100 * 100ULL;
}
double monotonic_seconds(void) {
    static LARGE_INTEGER freq;
    static int init = 0;
    LARGE_INTEGER now;
    if (!init) { QueryPerformanceFrequency(&freq); init = 1; }
    QueryPerformanceCounter(&now);
    return (double)now.QuadPart / (double)freq.QuadPart;
}

/* ---------- wide path helpers ---------- */
wchar_t *wcs_join(const wchar_t *dir, const wchar_t *name) {
    size_t dl = wcslen(dir), nl = wcslen(name);
    int sep = dl > 0 && dir[dl - 1] != L'\\' && dir[dl - 1] != L'/';
    wchar_t *r = xmalloc((dl + nl + 2) * sizeof(wchar_t));
    memcpy(r, dir, dl * sizeof(wchar_t));
    size_t k = dl;
    if (sep) r[k++] = L'\\';
    memcpy(r + k, name, (nl + 1) * sizeof(wchar_t));
    return r;
}
wchar_t *path_dirname(const wchar_t *path) {
    size_t len = wcslen(path);
    size_t slash = (size_t)-1;
    for (size_t i = len; i > 0; i--) {
        if (path[i - 1] == L'\\' || path[i - 1] == L'/') { slash = i - 1; break; }
    }
    if (slash == (size_t)-1) return xwcsdup(L".");
    if (slash == 0) return xwcsdup(L"\\");
    size_t n = slash;
    if (n == 2 && path[1] == L':') n = 3;
    wchar_t *r = xmalloc((n + 1) * sizeof(wchar_t));
    memcpy(r, path, n * sizeof(wchar_t));
    r[n] = 0;
    return r;
}
int lstat_fd(const wchar_t *path, WIN32_FIND_DATAW *fd) {
    HANDLE h = FindFirstFileW(path, fd);
    if (h == INVALID_HANDLE_VALUE) {
        DWORD err = GetLastError();
        if (err == ERROR_FILE_NOT_FOUND || err == ERROR_PATH_NOT_FOUND) return 0;
        return -1;
    }
    FindClose(h);
    return 1;
}
int path_is_link(const wchar_t *path) {
    WIN32_FIND_DATAW fd;
    int r = lstat_fd(path, &fd);
    if (r != 1) return 0;
    return (fd.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0;
}
int path_is_dir(const wchar_t *path) {
    WIN32_FIND_DATAW fd;
    int r = lstat_fd(path, &fd);
    if (r != 1) return 0;
    return (fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0;
}
int path_is_file(const wchar_t *path) {
    WIN32_FIND_DATAW fd;
    int r = lstat_fd(path, &fd);
    if (r != 1) return 0;
    return (fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) == 0;
}
static int ensure_dir_one(const wchar_t *path) {
    DWORD attrs = GetFileAttributesW(path);
    if (attrs != INVALID_FILE_ATTRIBUTES) return (attrs & FILE_ATTRIBUTE_DIRECTORY) != 0;
    if (CreateDirectoryW(path, NULL)) return 1;
    DWORD err = GetLastError();
    if (err == ERROR_ALREADY_EXISTS) {
        attrs = GetFileAttributesW(path);
        return attrs != INVALID_FILE_ATTRIBUTES && (attrs & FILE_ATTRIBUTE_DIRECTORY) != 0;
    }
    return 0;
}
int mkdir_p(const wchar_t *path) {
    size_t len = wcslen(path);
    if (len == 0) return 0;
    wchar_t *buf = xwcsdup(path);
    /* strip trailing separators except root */
    while (len > 1 && (buf[len - 1] == L'\\' || buf[len - 1] == L'/')) {
        if (len == 3 && buf[1] == L':') break;
        buf[--len] = 0;
    }
    size_t start = 0;
    if (len >= 3 && buf[1] == L':' && (buf[2] == L'\\' || buf[2] == L'/')) start = 3;
    else if (len >= 2 && buf[0] == L'\\' && buf[1] == L'\\') {
        /* skip \\server\share */
        size_t i = 2;
        while (i < len && buf[i] != L'\\' && buf[i] != L'/') i++;
        if (i < len) i++;
        while (i < len && buf[i] != L'\\' && buf[i] != L'/') i++;
        start = i;
    } else if (len >= 1 && (buf[0] == L'\\' || buf[0] == L'/')) start = 1;
    int ok = 1;
    for (size_t i = start; i <= len; i++) {
        if (i == len || buf[i] == L'\\' || buf[i] == L'/') {
            if (i == start) continue;
            wchar_t saved = buf[i];
            buf[i] = 0;
            if (buf[0] && !ensure_dir_one(buf)) { ok = 0; break; }
            buf[i] = saved;
        }
    }
    if (ok) ok = ensure_dir_one(buf);
    free(buf);
    return ok;
}
int force_unlink(const wchar_t *path) {
    if (DeleteFileW(path)) return 1;
    DWORD err = GetLastError();
    if (err == ERROR_FILE_NOT_FOUND || err == ERROR_PATH_NOT_FOUND) return 1;
    DWORD attrs = GetFileAttributesW(path);
    if (attrs != INVALID_FILE_ATTRIBUTES) {
        SetFileAttributesW(path, attrs & ~FILE_ATTRIBUTE_READONLY);
        if (DeleteFileW(path)) return 1;
    }
    return 0;
}
int force_rmdir(const wchar_t *path) {
    if (RemoveDirectoryW(path)) return 1;
    DWORD err = GetLastError();
    if (err == ERROR_FILE_NOT_FOUND || err == ERROR_PATH_NOT_FOUND) return 1;
    DWORD attrs = GetFileAttributesW(path);
    if (attrs != INVALID_FILE_ATTRIBUTES) {
        SetFileAttributesW(path, attrs & ~FILE_ATTRIBUTE_READONLY);
        if (RemoveDirectoryW(path)) return 1;
    }
    return 0;
}
void remove_entry(const wchar_t *path) {
    WIN32_FIND_DATAW fd;
    int r = lstat_fd(path, &fd);
    if (r != 1) return;
    if (fd.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) {
        if (!DeleteFileW(path)) RemoveDirectoryW(path);
        return;
    }
    if (fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) {
        wchar_t *pat = wcs_join(path, L"*");
        WIN32_FIND_DATAW child;
        HANDLE h = FindFirstFileW(pat, &child);
        if (h != INVALID_HANDLE_VALUE) {
            do {
                if (wcscmp(child.cFileName, L".") == 0 || wcscmp(child.cFileName, L"..") == 0) continue;
                wchar_t *cp = wcs_join(path, child.cFileName);
                remove_entry(cp);
                free(cp);
            } while (FindNextFileW(h, &child));
            FindClose(h);
        }
        free(pat);
        force_rmdir(path);
        return;
    }
    force_unlink(path);
}
int remove_tree_best_effort(const wchar_t *path) { remove_entry(path); return 1; }
int path_read_file(const wchar_t *path, unsigned char **out, size_t *out_len) {
    HANDLE h = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                           NULL, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, NULL);
    if (h == INVALID_HANDLE_VALUE) {
        DWORD err = GetLastError();
        if (err == ERROR_FILE_NOT_FOUND || err == ERROR_PATH_NOT_FOUND) return -1;
        return -2;
    }
    LARGE_INTEGER sz;
    if (!GetFileSizeEx(h, &sz) || sz.QuadPart < 0 || (uint64_t)sz.QuadPart > (uint64_t)256 * 1024 * 1024) {
        CloseHandle(h);
        return -2;
    }
    size_t total = (size_t)sz.QuadPart;
    unsigned char *buf = xmalloc(total + 1);
    size_t got = 0;
    while (got < total) {
        DWORD chunk = 0;
        DWORD want = (DWORD)((total - got) > 0x10000000U ? 0x10000000U : (total - got));
        if (!ReadFile(h, buf + got, want, &chunk, NULL)) {
            CloseHandle(h);
            free(buf);
            return -2;
        }
        if (chunk == 0) break;
        got += chunk;
    }
    CloseHandle(h);
    if (got != total) { free(buf); return -2; }
    buf[got] = 0;
    *out = buf;
    *out_len = got;
    return 0;
}
int atomic_write_file(const wchar_t *path, const void *data, size_t len, int durable) {
    wchar_t *dir = path_dirname(path);
    int ok = mkdir_p(dir);
    if (!ok) { free(dir); return 0; }
    wchar_t *tmp = NULL;
    HANDLE h = INVALID_HANDLE_VALUE;
    for (int attempt = 0; attempt < 16; attempt++) {
        unsigned char rnd[8];
        random_bytes(rnd, sizeof(rnd));
        char hex[17];
        hex_lower(rnd, sizeof(rnd), hex);
        char name[64];
        snprintf(name, sizeof(name), ".write-%s.tmp", hex);
        wchar_t *wname = utf8_to_wide(name);
        if (!wname) break;
        tmp = wcs_join(dir, wname);
        free(wname);
        h = CreateFileW(tmp, GENERIC_WRITE, 0, NULL, CREATE_NEW, FILE_ATTRIBUTE_NORMAL, NULL);
        if (h != INVALID_HANDLE_VALUE) break;
        DWORD err = GetLastError();
        free(tmp); tmp = NULL;
        if (err != ERROR_FILE_EXISTS && err != ERROR_ALREADY_EXISTS) break;
    }
    free(dir);
    if (!tmp || h == INVALID_HANDLE_VALUE) { free(tmp); return 0; }
    size_t written = 0;
    while (written < len) {
        DWORD chunk = 0;
        DWORD want = (DWORD)((len - written) > 0x10000000U ? 0x10000000U : (len - written));
        if (!WriteFile(h, (const unsigned char *)data + written, want, &chunk, NULL) || chunk == 0) {
            CloseHandle(h); DeleteFileW(tmp); free(tmp); return 0;
        }
        written += chunk;
    }
    if (durable) FlushFileBuffers(h);
    CloseHandle(h);
    if (!MoveFileExW(tmp, path, MOVEFILE_REPLACE_EXISTING)) {
        DeleteFileW(tmp);
        free(tmp);
        return 0;
    }
    free(tmp);
    return 1;
}
wchar_t *full_path_w(const wchar_t *path) {
    DWORD need = GetFullPathNameW(path, 0, NULL, NULL);
    if (!need) return xwcsdup(path);
    wchar_t *buf = xmalloc(((size_t)need + 2) * sizeof(wchar_t));
    DWORD n = GetFullPathNameW(path, need + 1, buf, NULL);
    if (!n || n > need) { free(buf); return xwcsdup(path); }
    size_t len = n;
    while (len > 1 && (buf[len - 1] == L'\\' || buf[len - 1] == L'/')) {
        if (len == 3 && buf[1] == L':') break;
        buf[--len] = 0;
    }
    return buf;
}
static int resolve_existing(const wchar_t *path, wchar_t **out) {
    HANDLE h = CreateFileW(path, 0, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                           NULL, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, NULL);
    if (h == INVALID_HANDLE_VALUE) {
        h = CreateFileW(path, FILE_READ_ATTRIBUTES, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                        NULL, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, NULL);
    }
    if (h == INVALID_HANDLE_VALUE) return 0;
    DWORD cap = 512;
    wchar_t *buf = NULL;
    for (;;) {
        buf = xmalloc(((size_t)cap + 1) * sizeof(wchar_t));
        DWORD n = GetFinalPathNameByHandleW(h, buf, cap, FILE_NAME_NORMALIZED | VOLUME_NAME_DOS);
        if (n == 0) { free(buf); CloseHandle(h); return 0; }
        if (n < cap) { buf[n] = 0; break; }
        free(buf);
        cap = n + 2;
    }
    CloseHandle(h);
    wchar_t *res;
    if (wcsncmp(buf, L"\\\\?\\UNC\\", 8) == 0) {
        size_t bl = wcslen(buf + 8);
        res = xmalloc((bl + 3) * sizeof(wchar_t));
        res[0] = L'\\'; res[1] = L'\\';
        memcpy(res + 2, buf + 8, (bl + 1) * sizeof(wchar_t));
    } else if (wcsncmp(buf, L"\\\\?\\", 4) == 0) {
        res = xwcsdup(buf + 4);
    } else {
        res = xwcsdup(buf);
    }
    free(buf);
    *out = res;
    return 1;
}
static size_t path_root_len(const wchar_t *p, size_t n) {
    if (n >= 3 && p[1] == L':' && (p[2] == L'\\' || p[2] == L'/')) return 3;
    if (n >= 2 && p[0] == L'\\' && p[1] == L'\\') {
        size_t i = 2;
        while (i < n && p[i] != L'\\' && p[i] != L'/') i++;
        if (i >= n) return n;
        i++;
        while (i < n && p[i] != L'\\' && p[i] != L'/') i++;
        return i;
    }
    if (n >= 1 && (p[0] == L'\\' || p[0] == L'/')) return 1;
    return 0;
}
int realpath_win(const wchar_t *path, wchar_t **out) {
    wchar_t *full = full_path_w(path);
    wchar_t *cur = xwcsdup(full);
    StrBuf rest; /* wide characters, no terminator */
    sb_init(&rest);
    for (;;) {
        wchar_t *resolved = NULL;
        if (resolve_existing(cur, &resolved)) {
            if (rest.len == 0) {
                *out = resolved;
            } else {
                size_t rl = wcslen(resolved);
                StrBuf comb;
                sb_init(&comb);
                sb_append(&comb, resolved, rl * sizeof(wchar_t));
                if (rl > 0 && resolved[rl - 1] != L'\\' && resolved[rl - 1] != L'/') {
                    wchar_t s = L'\\';
                    sb_append(&comb, &s, sizeof(wchar_t));
                }
                sb_append(&comb, rest.data, rest.len);
                wchar_t z = 0;
                sb_append(&comb, &z, sizeof(wchar_t));
                *out = (wchar_t *)sb_detach(&comb);
                free(resolved);
            }
            sb_free(&rest); free(cur); free(full);
            return 1;
        }
        size_t cl = wcslen(cur);
        size_t root = path_root_len(cur, cl);
        if (cl <= root) {
            StrBuf comb;
            sb_init(&comb);
            sb_append(&comb, cur, cl * sizeof(wchar_t));
            if (rest.len > 0) {
                if (cl > 0 && cur[cl - 1] != L'\\' && cur[cl - 1] != L'/') {
                    wchar_t s = L'\\';
                    sb_append(&comb, &s, sizeof(wchar_t));
                }
                sb_append(&comb, rest.data, rest.len);
            }
            wchar_t z = 0;
            sb_append(&comb, &z, sizeof(wchar_t));
            *out = (wchar_t *)sb_detach(&comb);
            sb_free(&rest); free(cur); free(full);
            return 1;
        }
        size_t slash = cl;
        while (slash > 0 && cur[slash - 1] != L'\\' && cur[slash - 1] != L'/') slash--;
        size_t comp_start = slash;
        size_t new_len = slash > 0 ? slash - 1 : 0;
        if (new_len == 2 && cur[1] == L':') new_len = 3;
        StrBuf nr;
        sb_init(&nr);
        sb_append(&nr, cur + comp_start, (cl - comp_start) * sizeof(wchar_t));
        if (rest.len > 0) {
            wchar_t s = L'\\';
            sb_append(&nr, &s, sizeof(wchar_t));
            sb_append(&nr, rest.data, rest.len);
        }
        sb_free(&rest);
        rest = nr;
        cur[new_len] = 0;
    }
}
int path_is_inside_or_equal(const wchar_t *base, const wchar_t *real) {
    int bl = (int)wcslen(base);
    int rl = (int)wcslen(real);
    while (bl > 1 && base[bl - 1] == L'\\' && !(bl == 3 && base[1] == L':')) bl--;
    if (bl > rl) return 0;
    if (CompareStringOrdinal(base, bl, real, bl, TRUE) != CSTR_EQUAL) return 0;
    if (rl == bl) return 1;
    if (base[bl - 1] == L'\\') return 1;
    return real[bl] == L'\\';
}
int resolves_inside_path(const wchar_t *base_real, const wchar_t *path) {
    wchar_t *rp = NULL;
    if (!realpath_win(path, &rp)) return 0;
    int ok = path_is_inside_or_equal(base_real, rp);
    free(rp);
    return ok;
}
