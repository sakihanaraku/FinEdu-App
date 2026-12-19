#ifndef FINEDU_UTIL_H
#define FINEDU_UTIL_H

#define _WIN32_WINNT 0x0601
#include <stddef.h>
#include <stdint.h>
#include <wchar.h>
#include <windows.h>

/* ---------- memory / string buffer ---------- */
void *xmalloc(size_t n);
void *xcalloc(size_t n, size_t size);
void *xrealloc(void *p, size_t n);
char *xstrdup(const char *s);
char *xstrndup(const char *s, size_t n);
wchar_t *xwcsdup(const wchar_t *s);

typedef struct {
    char *data;
    size_t len;
    size_t cap;
} StrBuf;

void sb_init(StrBuf *sb);
void sb_free(StrBuf *sb);
void sb_clear(StrBuf *sb);
void sb_reserve(StrBuf *sb, size_t extra);
void sb_append(StrBuf *sb, const void *data, size_t len);
void sb_append_cstr(StrBuf *sb, const char *s);
void sb_append_char(StrBuf *sb, char c);
void sb_appendf(StrBuf *sb, const char *fmt, ...);
void sb_append_u64(StrBuf *sb, uint64_t v);
void sb_append_u128(StrBuf *sb, unsigned __int128 v);
char *sb_detach(StrBuf *sb); /* NUL terminated, resets buffer */

/* ---------- UTF-8 / UTF-16 helpers ---------- */
int utf8_valid_n(const unsigned char *s, size_t n);
int utf8_decode_one(const unsigned char *s, size_t n, size_t *i, uint32_t *cp);
void sb_append_cp(StrBuf *sb, uint32_t cp);
wchar_t *utf8_to_wide_n(const char *s, size_t len);
wchar_t *utf8_to_wide(const char *s);
char *wide_to_utf8_n(const wchar_t *s, size_t len);
char *wide_to_utf8(const wchar_t *s);
char *utf8_sanitize(const unsigned char *raw, size_t len, size_t *out_len);
size_t utf8_units_n(const char *s, size_t len); /* UTF-16 code units */
int py_is_space_cp(uint32_t cp);
void py_strip_range(const char *s, size_t len, size_t *out_start, size_t *out_end);
char *utf8_fold_n(const char *s, size_t len, size_t *out_len);
int bytes_contains(const char *hay, size_t hay_len, const char *needle, size_t needle_len);

/* ---------- contract validators ---------- */
int mem_equal(const void *a, size_t alen, const void *b, size_t blen);
int ct_equal_bytes(const void *a, size_t alen, const void *b, size_t blen);
int id_pattern_ok_n(const char *s, size_t len);
int username_pattern_ok_n(const char *s, size_t len);
const char *role_for_username_n(const char *s, size_t len);
int is_sha256_hex_n(const char *s, size_t len, int lower_only);
void ascii_lower_copy(const char *in, size_t len, char *out);
int valid_file_name_n(const char *name, size_t len);
int kind_extension_ok_n(const char *kind, const char *name, size_t len);
int valid_content(const char *kind, const char *file_name, const unsigned char *data, size_t len);
int valid_text_bytes(const unsigned char *data, size_t len);
int valid_pdf_bytes(const unsigned char *data, size_t len);
int valid_office_bytes(const char *ext, const unsigned char *data, size_t len);

/* ---------- JSON encoding (Python json.dumps ensure_ascii=False) ---------- */
void sb_append_json_string(StrBuf *sb, const char *s, size_t len);

/* ---------- time ---------- */
/* Matches datetime.fromtimestamp on this Windows CPython: up to year 3001. */
#define FINEDU_MAX_VALID_NS ((unsigned __int128)32536850399ULL * 1000000000ULL + 999999999ULL)
#define FINEDU_MAX_SORTABLE_NS (FINEDU_MAX_VALID_NS - (unsigned __int128)1000000000ULL)
int format_time_ns(unsigned __int128 ns, char out[32]);
int can_sort_later_ns(unsigned __int128 ns);
uint64_t now_unix_ns_precise(void);
double monotonic_seconds(void);

/* ---------- wide path helpers ---------- */
wchar_t *wcs_join(const wchar_t *dir, const wchar_t *name);
wchar_t *path_dirname(const wchar_t *path);
int lstat_fd(const wchar_t *path, WIN32_FIND_DATAW *fd); /* 1 found, 0 missing, -1 error */
int path_is_link(const wchar_t *path);
int path_is_dir(const wchar_t *path);
int path_is_file(const wchar_t *path);
int mkdir_p(const wchar_t *path);
void remove_entry(const wchar_t *path);
int force_unlink(const wchar_t *path);
int force_rmdir(const wchar_t *path);
int path_read_file(const wchar_t *path, unsigned char **out, size_t *out_len); /* 0 ok, -1 missing, -2 error */
int atomic_write_file(const wchar_t *path, const void *data, size_t len, int durable);
wchar_t *full_path_w(const wchar_t *path);
int realpath_win(const wchar_t *path, wchar_t **out);
int path_is_inside_or_equal(const wchar_t *base, const wchar_t *real);
int resolves_inside_path(const wchar_t *base_real, const wchar_t *path);
int remove_tree_best_effort(const wchar_t *path);

#endif
