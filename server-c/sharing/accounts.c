#include "accounts.h"
#include "crypto.h"
#include "json.h"

#include <windows.h>
#include <stdlib.h>
#include <string.h>

/* ---- minimal SQLite 3 C API declarations (linked directly to sqlite3.dll) ---- */
typedef struct sqlite3 sqlite3;
typedef struct sqlite3_stmt sqlite3_stmt;
#define SQLITE_OK 0
#define SQLITE_ROW 100
#define SQLITE_DONE 101
#define SQLITE_OPEN_READONLY 0x00000001
#define SQLITE_INTEGER 1
#define SQLITE_TEXT 3
#define SQLITE_BLOB 4
#define SQLITE_TRANSIENT ((void (*)(void *))-1)

extern int sqlite3_initialize(void);
extern int sqlite3_open_v2(const char *filename, sqlite3 **ppDb, int flags, const char *zVfs);
extern int sqlite3_close(sqlite3 *db);
extern int sqlite3_prepare_v2(sqlite3 *db, const char *zSql, int nByte, sqlite3_stmt **ppStmt, const char **pzTail);
extern int sqlite3_step(sqlite3_stmt *stmt);
extern int sqlite3_finalize(sqlite3_stmt *stmt);
extern int sqlite3_bind_text(sqlite3_stmt *stmt, int idx, const char *val, int n, void (*destructor)(void *));
extern int sqlite3_column_type(sqlite3_stmt *stmt, int col);
extern const unsigned char *sqlite3_column_text(sqlite3_stmt *stmt, int col);
extern const void *sqlite3_column_blob(sqlite3_stmt *stmt, int col);
extern int sqlite3_column_bytes(sqlite3_stmt *stmt, int col);
extern long long sqlite3_column_int64(sqlite3_stmt *stmt, int col);

#define ALGORITHM_NAME "pbkdf2_sha256"
#define MIN_ITERATIONS 100000
#define MAX_ITERATIONS 5000000
#define MAX_DATABASE_BYTES (4ULL * 1024 * 1024)
#define MAX_TOKENS 8
#define MAX_FAILURES 5
#define FAILURE_WINDOW 60.0

struct Auth {
    wchar_t *db_path;
    int load_error;
    CRITICAL_SECTION cs;
    struct {
        char *token;
        char *username;
        double issued;
    } tokens[MAX_TOKENS];
    int n_tokens;
    struct FailEntry {
        char *username;
        double times[MAX_FAILURES];
        int n_times;
    } *fails;
    size_t n_fails;
    size_t cap_fails;
};

static int db_open_ro(const wchar_t *path, sqlite3 **out) {
    WIN32_FILE_ATTRIBUTE_DATA fa;
    if (!GetFileAttributesExW(path, GetFileExInfoStandard, &fa)) return 0;
    if (fa.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) return 0;
    uint64_t size = ((uint64_t)fa.nFileSizeHigh << 32) | (uint64_t)fa.nFileSizeLow;
    if (size == 0 || size > MAX_DATABASE_BYTES) return 0;
    char *u8 = wide_to_utf8(path);
    if (!u8) return 0;
    sqlite3 *db = NULL;
    int rc = sqlite3_open_v2(u8, &db, SQLITE_OPEN_READONLY, NULL);
    free(u8);
    if (rc != SQLITE_OK) {
        if (db) sqlite3_close(db);
        return 0;
    }
    sqlite3_stmt *st = NULL;
    if (sqlite3_prepare_v2(db, "PRAGMA user_version", -1, &st, NULL) != SQLITE_OK) {
        sqlite3_close(db);
        return 0;
    }
    int version = -1;
    if (sqlite3_step(st) == SQLITE_ROW) version = (int)sqlite3_column_int64(st, 0);
    sqlite3_finalize(st);
    if (!(version == 1 || version == 2 || version == 3)) {
        sqlite3_close(db);
        return 0;
    }
    *out = db;
    return 1;
}

static int valid_password_columns(sqlite3_stmt *st, int base, int *iterations_out,
                                  unsigned char salt_out[16], unsigned char hash_out[32]) {
    if (sqlite3_column_type(st, base) != SQLITE_TEXT) return 0;
    const unsigned char *alg = sqlite3_column_text(st, base);
    int alglen = sqlite3_column_bytes(st, base);
    if (!alg || alglen != (int)strlen(ALGORITHM_NAME) || memcmp(alg, ALGORITHM_NAME, (size_t)alglen) != 0) return 0;
    if (sqlite3_column_type(st, base + 1) != SQLITE_INTEGER) return 0;
    long long it = sqlite3_column_int64(st, base + 1);
    if (it < MIN_ITERATIONS || it > MAX_ITERATIONS) return 0;
    if (sqlite3_column_type(st, base + 2) != SQLITE_BLOB || sqlite3_column_bytes(st, base + 2) != 16) return 0;
    if (sqlite3_column_type(st, base + 3) != SQLITE_BLOB || sqlite3_column_bytes(st, base + 3) != 32) return 0;
    const void *sp = sqlite3_column_blob(st, base + 2);
    const void *hp = sqlite3_column_blob(st, base + 3);
    if (!sp || !hp) return 0;
    if (salt_out) memcpy(salt_out, sp, 16);
    if (hash_out) memcpy(hash_out, hp, 32);
    if (iterations_out) *iterations_out = (int)it;
    return 1;
}

static char **db_names(const wchar_t *path, size_t *out_n) {
    sqlite3 *db = NULL;
    if (!db_open_ro(path, &db)) return NULL;
    sqlite3_stmt *st = NULL;
    const char *sql = "SELECT username, algorithm, iterations, salt, password_hash FROM accounts ORDER BY rowid";
    if (sqlite3_prepare_v2(db, sql, -1, &st, NULL) != SQLITE_OK) {
        sqlite3_close(db);
        return NULL;
    }
    char **names = NULL;
    size_t n = 0, cap = 0;
    int ok = 1;
    for (;;) {
        int rc = sqlite3_step(st);
        if (rc == SQLITE_DONE) break;
        if (rc != SQLITE_ROW) { ok = 0; break; }
        if (sqlite3_column_type(st, 0) != SQLITE_TEXT) { ok = 0; break; }
        const unsigned char *uname = sqlite3_column_text(st, 0);
        int ulen = sqlite3_column_bytes(st, 0);
        if (!uname || ulen <= 0) { ok = 0; break; }
        if (!valid_password_columns(st, 1, NULL, NULL, NULL)) { ok = 0; break; }
        if (n == cap) {
            cap = cap ? cap * 2 : 4;
            names = xrealloc(names, cap * sizeof(char *));
        }
        names[n++] = xstrndup((const char *)uname, (size_t)ulen);
    }
    sqlite3_finalize(st);
    sqlite3_close(db);
    if (!ok || n == 0) {
        for (size_t i = 0; i < n; i++) free(names[i]);
        free(names);
        return NULL;
    }
    *out_n = n;
    return names;
}

enum { REC_FOUND = 0, REC_NOROW = 1, REC_ERROR = 2 };

static int db_get(const wchar_t *path, const char *username, size_t ulen,
                  int *iterations_out, unsigned char salt_out[16], unsigned char hash_out[32]) {
    if (memchr(username, 0, ulen)) return REC_NOROW;
    sqlite3 *db = NULL;
    if (!db_open_ro(path, &db)) return REC_ERROR;
    sqlite3_stmt *st = NULL;
    const char *sql = "SELECT algorithm, iterations, salt, password_hash FROM accounts WHERE username = ?";
    if (sqlite3_prepare_v2(db, sql, -1, &st, NULL) != SQLITE_OK) {
        sqlite3_close(db);
        return REC_ERROR;
    }
    if (sqlite3_bind_text(st, 1, username, (int)ulen, SQLITE_TRANSIENT) != SQLITE_OK) {
        sqlite3_finalize(st);
        sqlite3_close(db);
        return REC_ERROR;
    }
    int rc = sqlite3_step(st);
    int result;
    if (rc == SQLITE_DONE) result = REC_NOROW;
    else if (rc != SQLITE_ROW) result = REC_ERROR;
    else if (valid_password_columns(st, 0, iterations_out, salt_out, hash_out)) result = REC_FOUND;
    else result = REC_ERROR;
    sqlite3_finalize(st);
    sqlite3_close(db);
    return result;
}

Auth *auth_create(const wchar_t *db_path) {
    Auth *a = xcalloc(1, sizeof(Auth));
    a->db_path = xwcsdup(db_path);
    InitializeCriticalSection(&a->cs);
    return a;
}
void auth_destroy(Auth *a) {
    if (!a) return;
    for (int i = 0; i < a->n_tokens; i++) {
        free(a->tokens[i].token);
        free(a->tokens[i].username);
    }
    for (size_t i = 0; i < a->n_fails; i++) free(a->fails[i].username);
    free(a->fails);
    DeleteCriticalSection(&a->cs);
    free(a->db_path);
    free(a);
}
void auth_load(Auth *a) {
    size_t n = 0;
    char **names = db_names(a->db_path, &n);
    if (names) {
        for (size_t i = 0; i < n; i++) free(names[i]);
        free(names);
        a->load_error = 0;
    } else {
        a->load_error = 1;
    }
}
static int token_equals(const char *known, const char *token, size_t len) {
    size_t kl = strlen(known);
    return ct_equal_bytes(known, kl, token, len);
}
int auth_verify_token(Auth *a, const char *token, size_t len) {
    int ok = 0;
    EnterCriticalSection(&a->cs);
    for (int i = 0; i < a->n_tokens; i++) {
        if (token_equals(a->tokens[i].token, token, len)) { ok = 1; break; }
    }
    LeaveCriticalSection(&a->cs);
    return ok;
}
char *auth_username_for_token(Auth *a, const char *token, size_t len) {
    char *result = NULL;
    EnterCriticalSection(&a->cs);
    for (int i = 0; i < a->n_tokens; i++) {
        if (token_equals(a->tokens[i].token, token, len)) {
            result = xstrdup(a->tokens[i].username);
            break;
        }
    }
    LeaveCriticalSection(&a->cs);
    return result;
}
void auth_logout_token(Auth *a, const char *token, size_t len) {
    EnterCriticalSection(&a->cs);
    for (int i = 0; i < a->n_tokens; i++) {
        if (token_equals(a->tokens[i].token, token, len)) {
            free(a->tokens[i].token);
            free(a->tokens[i].username);
            for (int j = i; j + 1 < a->n_tokens; j++) a->tokens[j] = a->tokens[j + 1];
            a->n_tokens--;
            break;
        }
    }
    LeaveCriticalSection(&a->cs);
}
void auth_state_json(Auth *a, const char *bearer, size_t bearer_len, StrBuf *out) {
    size_t n = 0;
    char **names = NULL;
    if (!a->load_error) names = db_names(a->db_path, &n);
    int authenticated = auth_verify_token(a, bearer, bearer_len);
    int initialized = names != NULL && n > 0;
    sb_append_cstr(out, "{\"initialized\":");
    sb_append_cstr(out, initialized ? "true" : "false");
    sb_append_cstr(out, ",\"authenticated\":");
    sb_append_cstr(out, authenticated ? "true" : "false");
    sb_append_cstr(out, ",\"loadError\":");
    sb_append_cstr(out, initialized ? "false" : "true");
    sb_append_cstr(out, ",\"accounts\":[");
    if (names) {
        for (size_t i = 0; i < n; i++) {
            if (i) sb_append_char(out, ',');
            sb_append_json_string(out, names[i], strlen(names[i]));
            free(names[i]);
        }
        free(names);
    }
    sb_append_cstr(out, "]}");
}
static struct FailEntry *failure_entry(Auth *a, const char *username, int create) {
    for (size_t i = 0; i < a->n_fails; i++) {
        if (strcmp(a->fails[i].username, username) == 0) return &a->fails[i];
    }
    if (!create) return NULL;
    if (a->n_fails == a->cap_fails) {
        a->cap_fails = a->cap_fails ? a->cap_fails * 2 : 8;
        a->fails = xrealloc(a->fails, a->cap_fails * sizeof(*a->fails));
    }
    struct FailEntry *e = &a->fails[a->n_fails++];
    memset(e, 0, sizeof(*e));
    e->username = xstrdup(username);
    return e;
}
int auth_login(Auth *a, const char *username, size_t username_len,
               const unsigned char *pwd, size_t pwd_len, char **out_token,
               unsigned char out_salt[16]) {
    EnterCriticalSection(&a->cs);
    if (a->load_error) {
        LeaveCriticalSection(&a->cs);
        return LOGIN_UNAVAILABLE;
    }
    int iterations = 0;
    unsigned char salt[16], hash[32];
    int rec = db_get(a->db_path, username, username_len, &iterations, salt, hash);
    if (rec == REC_ERROR) {
        LeaveCriticalSection(&a->cs);
        return LOGIN_UNAVAILABLE;
    }
    if (rec == REC_NOROW) {
        LeaveCriticalSection(&a->cs);
        return LOGIN_INVALID;
    }
    double now = monotonic_seconds();
    struct FailEntry *entry = failure_entry(a, username, 0);
    if (entry) {
        int keep = 0;
        for (int i = 0; i < entry->n_times; i++) {
            if (now - entry->times[i] < FAILURE_WINDOW) entry->times[keep++] = entry->times[i];
        }
        entry->n_times = keep;
        if (entry->n_times >= MAX_FAILURES) {
            LeaveCriticalSection(&a->cs);
            return LOGIN_LOCKED;
        }
    }
    unsigned char digest[32];
    if (!pbkdf2_hmac_sha256(pwd, pwd_len, salt, sizeof(salt), (unsigned long long)iterations, digest)) {
        LeaveCriticalSection(&a->cs);
        return LOGIN_UNAVAILABLE;
    }
    if (!ct_equal_bytes(digest, 32, hash, 32)) {
        entry = failure_entry(a, username, 1);
        if (entry->n_times < MAX_FAILURES) entry->times[entry->n_times++] = now;
        LeaveCriticalSection(&a->cs);
        return LOGIN_INVALID;
    }
    if (entry) entry->n_times = 0;
    if (out_salt) memcpy(out_salt, salt, 16);
    /* Issue a bearer token, keeping at most MAX_TOKENS live tokens (oldest evicted). */
    if (a->n_tokens >= MAX_TOKENS) {
        int oldest = 0;
        for (int i = 1; i < a->n_tokens; i++) {
            if (a->tokens[i].issued < a->tokens[oldest].issued) oldest = i;
        }
        free(a->tokens[oldest].token);
        free(a->tokens[oldest].username);
        for (int j = oldest; j + 1 < a->n_tokens; j++) a->tokens[j] = a->tokens[j + 1];
        a->n_tokens--;
    }
    unsigned char raw[32];
    random_bytes(raw, sizeof(raw));
    char *token = base64url_encode(raw, sizeof(raw));
    a->tokens[a->n_tokens].token = token;
    a->tokens[a->n_tokens].username = xstrdup(username);
    a->tokens[a->n_tokens].issued = now;
    a->n_tokens++;
    LeaveCriticalSection(&a->cs);
    *out_token = xstrdup(token);
    return LOGIN_OK;
}
