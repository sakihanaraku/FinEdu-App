#ifndef FINEDU_AUTHORITY_UTIL_H
#define FINEDU_AUTHORITY_UTIL_H

#ifndef _CRT_SECURE_NO_WARNINGS
#define _CRT_SECURE_NO_WARNINGS
#endif
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif

#include <windows.h>
#include <stddef.h>
#include <stdint.h>
#include <stdlib.h>
#include <string.h>
#include <stdio.h>

/* ---------- growable byte/string buffer ---------- */
typedef struct {
    char *data;
    size_t len;
    size_t cap;
} Buf;

void buf_init(Buf *b);
void buf_free(Buf *b);
void buf_reserve(Buf *b, size_t extra);
void buf_append(Buf *b, const void *p, size_t n);
void buf_puts(Buf *b, const char *s);
void buf_putc(Buf *b, char c);
void buf_printf(Buf *b, const char *fmt, ...);
void buf_u64(Buf *b, uint64_t v);
void buf_i64(Buf *b, int64_t v);
void buf_json_str(Buf *b, const char *s, size_t n); /* quoted, min-escaped like Python ensure_ascii=False */
char *buf_detach(Buf *b);                            /* NUL-terminated; resets buffer */

void *xmalloc(size_t n);
void *xcalloc(size_t n, size_t size);
void *xrealloc(void *p, size_t n);
char *xstrdup(const char *s);
char *xstrndup(const char *s, size_t n);

/* ---------- text helpers ---------- */
size_t utf8_count(const char *s, size_t len);        /* code points (bytes not continuation) */
int text_cp_ok(const char *s, size_t len, size_t low, size_t high); /* low<=cp count<=high, every cp>=32 */
int text_has_control(const char *s, size_t len);     /* any byte < 0x20 or 0x7f */
void py_strip(const char *s, size_t len, size_t *out_start, size_t *out_len);
int ct_equal(const void *a, size_t alen, const void *b, size_t blen);
int bytes_contains(const char *hay, size_t hay_len, const char *needle, size_t needle_len);

/* ---------- encodings ---------- */
void hex_lower(const unsigned char *in, size_t n, char *out); /* 2n hex chars + NUL */
size_t b64url_len(size_t n);                                  /* encoded chars without padding */
void b64url_encode(const unsigned char *in, size_t n, char *out); /* NUL terminated, out >= b64url_len(n)+1 */
int b64url_decode(const char *s, size_t len, unsigned char *out, size_t cap, size_t *out_len);

/* ---------- crypto primitives (Windows CNG) ---------- */
int sha256_parts(const void *p1, size_t n1, const void *p2, size_t n2, const void *p3, size_t n3,
                 unsigned char out[32]);
int sha512_parts(const void *p1, size_t n1, const void *p2, size_t n2, const void *p3, size_t n3,
                 unsigned char out[64]);
void random_bytes(unsigned char *out, size_t n);

/* ---------- wide/utf8 conversion ---------- */
char *wide_to_utf8(const wchar_t *s);

#endif
