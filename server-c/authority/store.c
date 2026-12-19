/* SQLite-backed authority database layer (dynamically loads sqlite3.dll). */
#include "store.h"

typedef struct sqlite3 sqlite3;
typedef struct sqlite3_stmt sqlite3_stmt;

#define SQLITE_OK 0
#define SQLITE_ROW 100
#define SQLITE_DONE 101
#define SQLITE_OPEN_READWRITE 0x00000002
#define SQLITE_OPEN_CREATE 0x00000004
#define SQLITE_OPEN_FULLMUTEX 0x00010000
#define SQLITE_TRANSIENT ((void (*)(void *))-1)

typedef struct {
    HMODULE mod;
    int (*open_v2)(const char *, sqlite3 **, int, const char *);
    int (*close)(sqlite3 *);
    int (*exec)(sqlite3 *, const char *, void *, void *, char **);
    int (*prepare_v2)(sqlite3 *, const char *, int, sqlite3_stmt **, const char **);
    int (*step)(sqlite3_stmt *);
    int (*finalize)(sqlite3_stmt *);
    int (*bind_text)(sqlite3_stmt *, int, const char *, int, void (*)(void *));
    int (*bind_int64)(sqlite3_stmt *, int, long long);
    int (*bind_null)(sqlite3_stmt *, int);
    const unsigned char *(*column_text)(sqlite3_stmt *, int);
    int (*column_bytes)(sqlite3_stmt *, int);
    long long (*column_int64)(sqlite3_stmt *, int);
    int (*column_type)(sqlite3_stmt *, int);
    int (*changes)(sqlite3 *);
    const char *(*errmsg)(sqlite3 *);
    int (*busy_timeout)(sqlite3 *, int);
    int (*initialize)(void);
} SqliteApi;

static SqliteApi g_sql;

static void set_err(char *errbuf, size_t errcap, const char *msg)
{
    if (errbuf && errcap) {
        snprintf(errbuf, errcap, "%s", msg);
    }
}

static int load_sqlite(char *errbuf, size_t errcap)
{
    wchar_t dll_path[1200];
    const char *env = getenv("SQLITE3_DLL");
    HMODULE mod = NULL;
    if (g_sql.mod) return 1;
    if (env && env[0]) {
        char *tmp = xstrdup(env);
        int wn = MultiByteToWideChar(CP_UTF8, 0, tmp, -1, dll_path, 0);
        if (wn > 0 && wn <= (int)(sizeof(dll_path) / sizeof(dll_path[0]))) {
            MultiByteToWideChar(CP_UTF8, 0, tmp, -1, dll_path, wn);
            mod = LoadLibraryW(dll_path);
        }
        free(tmp);
        if (!mod) {
            set_err(errbuf, errcap, "cannot load sqlite3.dll from SQLITE3_DLL");
            return 0;
        }
    } else {
        DWORD n = GetModuleFileNameW(NULL, dll_path, (DWORD)(sizeof(dll_path) / sizeof(dll_path[0])));
        if (n > 0 && n < (sizeof(dll_path) / sizeof(dll_path[0])) - 16) {
            wchar_t *slash = wcsrchr(dll_path, L'\\');
            if (slash) {
                wcscpy(slash + 1, L"sqlite3.dll");
                mod = LoadLibraryW(dll_path);
            }
        }
        if (!mod) mod = LoadLibraryW(L"sqlite3.dll");
        if (!mod) {
            set_err(errbuf, errcap, "cannot load sqlite3.dll (place it next to the executable or set SQLITE3_DLL)");
            return 0;
        }
    }
#define LOAD_SYM(field, name)                                                      \
    do {                                                                           \
        g_sql.field = NULL;                                                        \
        *(FARPROC *)&g_sql.field = GetProcAddress(mod, name);                      \
        if (!g_sql.field) {                                                        \
            set_err(errbuf, errcap, "sqlite3.dll is missing required export " name); \
            FreeLibrary(mod);                                                      \
            return 0;                                                              \
        }                                                                          \
    } while (0)
    LOAD_SYM(open_v2, "sqlite3_open_v2");
    LOAD_SYM(close, "sqlite3_close");
    LOAD_SYM(exec, "sqlite3_exec");
    LOAD_SYM(prepare_v2, "sqlite3_prepare_v2");
    LOAD_SYM(step, "sqlite3_step");
    LOAD_SYM(finalize, "sqlite3_finalize");
    LOAD_SYM(bind_text, "sqlite3_bind_text");
    LOAD_SYM(bind_int64, "sqlite3_bind_int64");
    LOAD_SYM(bind_null, "sqlite3_bind_null");
    LOAD_SYM(column_text, "sqlite3_column_text");
    LOAD_SYM(column_bytes, "sqlite3_column_bytes");
    LOAD_SYM(column_int64, "sqlite3_column_int64");
    LOAD_SYM(column_type, "sqlite3_column_type");
    LOAD_SYM(changes, "sqlite3_changes");
    LOAD_SYM(errmsg, "sqlite3_errmsg");
    LOAD_SYM(busy_timeout, "sqlite3_busy_timeout");
    LOAD_SYM(initialize, "sqlite3_initialize");
#undef LOAD_SYM
    /* Some builds (for example CPython's bundled sqlite3.dll) are compiled with
       SQLITE_OMIT_AUTOINIT, so sqlite3_open_v2() assumes initialization already
       happened. Call sqlite3_initialize() explicitly once after loading. */
    if (g_sql.initialize() != SQLITE_OK) {
        set_err(errbuf, errcap, "sqlite3_initialize failed");
        FreeLibrary(mod);
        return 0;
    }
    g_sql.mod = mod;
    return 1;
}

static const char *const SCHEMA[] = {
    "CREATE TABLE IF NOT EXISTS meta ("
    " key TEXT PRIMARY KEY,"
    " value TEXT NOT NULL"
    ")",
    "CREATE TABLE IF NOT EXISTS users ("
    " user_id TEXT PRIMARY KEY,"
    " login TEXT NOT NULL UNIQUE,"
    " role TEXT NOT NULL CHECK (role IN ('teacher', 'student')),"
    " status TEXT NOT NULL DEFAULT 'active' CHECK (status IN ('active', 'disabled')),"
    " created_at INTEGER NOT NULL,"
    " org TEXT NOT NULL DEFAULT 'default'"
    ")",
    "CREATE TABLE IF NOT EXISTS devices ("
    " device_id TEXT PRIMARY KEY,"
    " user_id TEXT NOT NULL REFERENCES users(user_id),"
    " secret_hash TEXT NOT NULL,"
    " label TEXT NOT NULL DEFAULT '',"
    " status TEXT NOT NULL DEFAULT 'active' CHECK (status IN ('active', 'revoked')),"
    " created_at INTEGER NOT NULL,"
    " last_seen_at INTEGER,"
    " revoked_at INTEGER,"
    " revoke_reason TEXT"
    ")",
    "CREATE TABLE IF NOT EXISTS enrollment_codes ("
    " code_hash TEXT PRIMARY KEY,"
    " user_id TEXT NOT NULL REFERENCES users(user_id),"
    " created_at INTEGER NOT NULL,"
    " expires_at INTEGER NOT NULL,"
    " used_at INTEGER,"
    " used_device_id TEXT"
    ")",
    "CREATE TABLE IF NOT EXISTS revocations ("
    " epoch INTEGER PRIMARY KEY,"
    " target_type TEXT NOT NULL CHECK (target_type IN ('user', 'device')),"
    " target_id TEXT NOT NULL,"
    " reason TEXT NOT NULL DEFAULT '',"
    " created_at INTEGER NOT NULL"
    ")",
    "CREATE TABLE IF NOT EXISTS audit ("
    " id INTEGER PRIMARY KEY AUTOINCREMENT,"
    " at INTEGER NOT NULL,"
    " event TEXT NOT NULL,"
    " subject TEXT,"
    " detail TEXT NOT NULL DEFAULT ''"
    ")",
    NULL
};

static int mkdir_parents(const char *utf8_path)
{
    wchar_t *wide = NULL;
    int wn = MultiByteToWideChar(CP_UTF8, 0, utf8_path, -1, NULL, 0);
    if (wn <= 0) return 0;
    wide = (wchar_t *)xmalloc((size_t)wn * sizeof(wchar_t));
    MultiByteToWideChar(CP_UTF8, 0, utf8_path, -1, wide, wn);
    for (wchar_t *p = wide + 1; *p; p++) {
        if (*p == L'\\' || *p == L'/') {
            wchar_t saved = *p;
            *p = L'\0';
            if (wide[0] && !(wide[1] == L':' && wide[2] == L'\0')) {
                CreateDirectoryW(wide, NULL);
            }
            *p = saved;
        }
    }
    free(wide);
    return 1;
}

static int exec_sql(Store *st, const char *sql)
{
    return g_sql.exec((sqlite3 *)st->db, sql, NULL, NULL, NULL) == SQLITE_OK;
}

int store_open(Store *st, const char *db_path_utf8, char *errbuf, size_t errcap)
{
    sqlite3 *db = NULL;
    memset(st, 0, sizeof(*st));
    if (!load_sqlite(errbuf, errcap)) return 0;
    mkdir_parents(db_path_utf8);
    if (g_sql.open_v2(db_path_utf8, &db, SQLITE_OPEN_READWRITE | SQLITE_OPEN_CREATE | SQLITE_OPEN_FULLMUTEX,
                      NULL) != SQLITE_OK) {
        set_err(errbuf, errcap, "cannot open database file");
        if (db) g_sql.close(db);
        return 0;
    }
    st->db = db;
    st->module = g_sql.mod;
    InitializeCriticalSection(&st->lock);
    g_sql.busy_timeout(db, 10000);
    exec_sql(st, "PRAGMA journal_mode = WAL");
    exec_sql(st, "PRAGMA foreign_keys = ON");
    for (int i = 0; SCHEMA[i]; i++) {
        if (!exec_sql(st, SCHEMA[i])) {
            set_err(errbuf, errcap, "cannot initialize database schema");
            return 0;
        }
    }
    /* Migration for databases created before organisations were introduced. */
    exec_sql(st, "ALTER TABLE users ADD COLUMN org TEXT NOT NULL DEFAULT 'default'");
    if (!exec_sql(st, "INSERT OR IGNORE INTO meta(key, value) VALUES ('revocation_epoch', '0')")) {
        set_err(errbuf, errcap, "cannot initialize database metadata");
        return 0;
    }
    return 1;
}

void store_close(Store *st)
{
    if (st->db) {
        g_sql.close((sqlite3 *)st->db);
        st->db = NULL;
    }
    DeleteCriticalSection(&st->lock);
}

/* ---------- small statement helpers (caller holds st->lock) ---------- */

typedef struct {
    Store *st;
    sqlite3_stmt *stmt;
} Stmt;

static int stmt_prepare(Store *st, Stmt *s, const char *sql)
{
    s->st = st;
    s->stmt = NULL;
    return g_sql.prepare_v2((sqlite3 *)st->db, sql, -1, &s->stmt, NULL) == SQLITE_OK;
}

static void stmt_finalize(Stmt *s)
{
    if (s->stmt) g_sql.finalize(s->stmt);
    s->stmt = NULL;
}

static void bind_text(Stmt *s, int idx, const char *text, size_t len)
{
    g_sql.bind_text(s->stmt, idx, text ? text : "", (int)len, SQLITE_TRANSIENT);
}

static void bind_cstr(Stmt *s, int idx, const char *text)
{
    bind_text(s, idx, text, text ? strlen(text) : 0);
}

static void bind_i64(Stmt *s, int idx, int64_t v)
{
    g_sql.bind_int64(s->stmt, idx, (long long)v);
}

static int64_t col_i64(Stmt *s, int idx)
{
    return (int64_t)g_sql.column_int64(s->stmt, idx);
}

static int col_is_null(Stmt *s, int idx)
{
    return g_sql.column_type(s->stmt, idx) == 5 /* SQLITE_NULL */;
}

static int col_text(Stmt *s, int idx, char *out, size_t cap)
{
    const unsigned char *p = g_sql.column_text(s->stmt, idx);
    int n = g_sql.column_bytes(s->stmt, idx);
    if (!p) {
        if (cap) out[0] = '\0';
        return 0;
    }
    if (n < 0) n = 0;
    if ((size_t)n >= cap) n = (int)cap - 1;
    memcpy(out, p, (size_t)n);
    out[n] = '\0';
    return n;
}

static int tx_begin(Store *st)
{
    return exec_sql(st, "BEGIN IMMEDIATE");
}

static void tx_rollback(Store *st)
{
    exec_sql(st, "ROLLBACK");
}

static int tx_commit(Store *st)
{
    return exec_sql(st, "COMMIT");
}

static int audit_insert(Store *st, int64_t at, const char *event, const char *subject, const char *detail)
{
    Stmt s;
    int ok;
    if (!stmt_prepare(st, &s, "INSERT INTO audit(at, event, subject, detail) VALUES (?, ?, ?, ?)")) return 0;
    bind_i64(&s, 1, at);
    bind_cstr(&s, 2, event);
    bind_cstr(&s, 3, subject);
    bind_text(&s, 4, detail, strlen(detail) > 200 ? 200 : strlen(detail));
    ok = g_sql.step(s.stmt) == SQLITE_DONE;
    stmt_finalize(&s);
    return ok;
}

static void hash_secret_hex(const char *value, size_t len, char out[65])
{
    unsigned char digest[32];
    sha256_parts(value, len, NULL, 0, NULL, 0, digest);
    hex_lower(digest, 32, out);
}

static void random_token_hex(char out[25])
{
    unsigned char rnd[12];
    random_bytes(rnd, sizeof(rnd));
    hex_lower(rnd, sizeof(rnd), out);
}

static void random_code(char out[33])
{
    unsigned char rnd[24];
    random_bytes(rnd, sizeof(rnd));
    b64url_encode(rnd, sizeof(rnd), out);
}

static int role_valid(const char *role, size_t len)
{
    return (len == 7 && memcmp(role, "teacher", 7) == 0) ||
           (len == 7 && memcmp(role, "student", 7) == 0);
}

static int login_valid(const char *login, size_t len, size_t *stripped_start, size_t *stripped_len)
{
    py_strip(login, len, stripped_start, stripped_len);
    if (*stripped_len == 0) return 0;
    if (!text_cp_ok(login + *stripped_start, *stripped_len, 1, 64)) return 0;
    if (text_has_control(login + *stripped_start, *stripped_len)) return 0;
    return 1;
}

int64_t store_epoch(Store *st)
{
    Stmt s;
    int64_t value = 0;
    EnterCriticalSection(&st->lock);
    if (stmt_prepare(st, &s, "SELECT value FROM meta WHERE key = 'revocation_epoch'")) {
        if (g_sql.step(s.stmt) == SQLITE_ROW) {
            char buf[32];
            col_text(&s, 0, buf, sizeof(buf));
            value = strtoll(buf, NULL, 10);
        }
        stmt_finalize(&s);
    }
    LeaveCriticalSection(&st->lock);
    return value;
}

/* Organisation id: 1-64 ASCII characters [A-Za-z0-9][A-Za-z0-9._-]*. */
static int org_valid(const char *org, size_t len)
{
    if (!org || len < 1 || len > 64) return 0;
    for (size_t i = 0; i < len; i++) {
        unsigned char c = (unsigned char)org[i];
        int alpha = (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9');
        if (i == 0) {
            if (!alpha) return 0;
        } else if (!alpha && c != '.' && c != '_' && c != '-') {
            return 0;
        }
    }
    return 1;
}

int store_create_user(Store *st, const char *login, size_t login_len, const char *role,
                      size_t role_len, const char *org, size_t org_len, int64_t now,
                      CreatedUser *out)
{
    size_t start = 0, len = 0;
    int rc = ST_ERR_AUTHORITY;
    memset(out, 0, sizeof(*out));
    if (!login_valid(login, login_len, &start, &len)) return ST_ERR_AUTHORITY;
    if (!role_valid(role, role_len)) return ST_ERR_AUTHORITY;
    if (!org) {
        org = "default";
        org_len = 7;
    }
    if (!org_valid(org, org_len)) return ST_ERR_AUTHORITY;

    EnterCriticalSection(&st->lock);
    if (!tx_begin(st)) goto done;
    {
        Stmt s;
        int exists = 0;
        if (!stmt_prepare(st, &s, "SELECT 1 FROM users WHERE login = ?")) {
            tx_rollback(st);
            rc = ST_ERR_INTERNAL;
            goto done;
        }
        bind_text(&s, 1, login + start, len);
        if (g_sql.step(s.stmt) == SQLITE_ROW) exists = 1;
        stmt_finalize(&s);
        if (exists) {
            tx_rollback(st);
            rc = ST_ERR_IDENTITY;
            goto done;
        }
    }
    {
        char user_id[32];
        Stmt s;
        memcpy(user_id, "usr_", 4);
        random_token_hex(user_id + 4);
        if (!stmt_prepare(st, &s, "INSERT INTO users(user_id, login, role, status, created_at, org) VALUES (?, ?, ?, 'active', ?, ?)")) {
            tx_rollback(st);
            rc = ST_ERR_INTERNAL;
            goto done;
        }
        bind_cstr(&s, 1, user_id);
        bind_text(&s, 2, login + start, len);
        bind_text(&s, 3, role, role_len);
        bind_i64(&s, 4, now);
        bind_text(&s, 5, org, org_len);
        if (g_sql.step(s.stmt) != SQLITE_DONE) {
            stmt_finalize(&s);
            tx_rollback(st);
            rc = ST_ERR_INTERNAL;
            goto done;
        }
        stmt_finalize(&s);
        if (!audit_insert(st, now, "user.created", user_id, "")) {
            tx_rollback(st);
            rc = ST_ERR_INTERNAL;
            goto done;
        }
        if (!tx_commit(st)) {
            tx_rollback(st);
            rc = ST_ERR_INTERNAL;
            goto done;
        }
        strcpy(out->user_id, user_id);
        if (len >= sizeof(out->login)) len = sizeof(out->login) - 1;
        memcpy(out->login, login + start, len);
        out->login[len] = '\0';
        out->login_len = len;
        memcpy(out->role, role, role_len);
        out->role[role_len] = '\0';
        if (org_len >= sizeof(out->org)) org_len = sizeof(out->org) - 1;
        memcpy(out->org, org, org_len);
        out->org[org_len] = '\0';
        rc = ST_OK;
    }
done:
    LeaveCriticalSection(&st->lock);
    return rc;
}

int store_create_enrollment(Store *st, const char *user_id, int has_ttl, int64_t ttl,
                            int64_t now, CreatedEnrollment *out)
{
    int rc = ST_ERR_AUTHORITY;
    memset(out, 0, sizeof(*out));
    if (has_ttl) {
        if (ttl < 60 || ttl > 86400) return ST_ERR_AUTHORITY;
    } else {
        ttl = 900;
    }
    EnterCriticalSection(&st->lock);
    if (!tx_begin(st)) {
        rc = ST_ERR_INTERNAL;
        goto done;
    }
    {
        Stmt s;
        int found = 0, active = 0;
        if (!stmt_prepare(st, &s, "SELECT status FROM users WHERE user_id = ?")) {
            tx_rollback(st);
            rc = ST_ERR_INTERNAL;
            goto done;
        }
        bind_cstr(&s, 1, user_id ? user_id : "");
        if (g_sql.step(s.stmt) == SQLITE_ROW) {
            char status[32];
            found = 1;
            col_text(&s, 0, status, sizeof(status));
            active = strcmp(status, "active") == 0;
        }
        stmt_finalize(&s);
        if (!found || !active) {
            tx_rollback(st);
            rc = ST_ERR_IDENTITY;
            goto done;
        }
    }
    {
        Stmt s;
        int64_t outstanding = 0;
        if (!stmt_prepare(st, &s, "SELECT COUNT(*) FROM enrollment_codes WHERE user_id = ? AND used_at IS NULL AND expires_at > ?")) {
            tx_rollback(st);
            rc = ST_ERR_INTERNAL;
            goto done;
        }
        bind_cstr(&s, 1, user_id);
        bind_i64(&s, 2, now);
        if (g_sql.step(s.stmt) == SQLITE_ROW) outstanding = col_i64(&s, 0);
        stmt_finalize(&s);
        if (outstanding >= 20) {
            tx_rollback(st);
            rc = ST_ERR_AUTHORITY;
            goto done;
        }
    }
    {
        char code[40];
        char code_hash[65];
        int64_t expires = now + ttl;
        Stmt s;
        random_code(code);
        hash_secret_hex(code, strlen(code), code_hash);
        if (!stmt_prepare(st, &s, "INSERT INTO enrollment_codes(code_hash, user_id, created_at, expires_at) VALUES (?, ?, ?, ?)")) {
            tx_rollback(st);
            rc = ST_ERR_INTERNAL;
            goto done;
        }
        bind_cstr(&s, 1, code_hash);
        bind_cstr(&s, 2, user_id);
        bind_i64(&s, 3, now);
        bind_i64(&s, 4, expires);
        if (g_sql.step(s.stmt) != SQLITE_DONE) {
            stmt_finalize(&s);
            tx_rollback(st);
            rc = ST_ERR_INTERNAL;
            goto done;
        }
        stmt_finalize(&s);
        if (!audit_insert(st, now, "enrollment.created", user_id, "") || !tx_commit(st)) {
            tx_rollback(st);
            rc = ST_ERR_INTERNAL;
            goto done;
        }
        strcpy(out->code, code);
        out->expires_at = expires;
        rc = ST_OK;
    }
done:
    LeaveCriticalSection(&st->lock);
    return rc;
}

int store_enroll(Store *st, const char *code, size_t code_len, const char *secret,
                 size_t secret_len, const char *label, size_t label_len, int64_t now,
                 Enrolled *out)
{
    int rc = ST_ERR_ENROLL;
    size_t code_cp, secret_cp, label_cp, ls = 0, ll = 0;
    memset(out, 0, sizeof(*out));
    code_cp = utf8_count(code, code_len);
    secret_cp = utf8_count(secret, secret_len);
    label_cp = utf8_count(label, label_len);
    if (code_cp < 16 || code_cp > 256) return ST_ERR_ENROLL;
    if (secret_cp < 32 || secret_cp > 256) return ST_ERR_ENROLL;
    if (label_cp > 64) return ST_ERR_ENROLL;
    for (size_t i = 0; i < label_len; i++) {
        if ((unsigned char)label[i] < 32) return ST_ERR_ENROLL;
    }
    py_strip(label, label_len, &ls, &ll);

    EnterCriticalSection(&st->lock);
    if (!tx_begin(st)) {
        rc = ST_ERR_INTERNAL;
        goto done;
    }
    {
        char code_hash[65];
        char device_id[32];
        char user_id[32];
        char role[16];
        int64_t expires_at = 0;
        int found = 0, used = 0, user_active = 0;
        Stmt s;
        hash_secret_hex(code, code_len, code_hash);
        if (!stmt_prepare(st, &s,
                          "SELECT e.user_id, e.expires_at, e.used_at, u.role, u.status "
                          "FROM enrollment_codes e JOIN users u ON u.user_id = e.user_id "
                          "WHERE e.code_hash = ?")) {
            tx_rollback(st);
            rc = ST_ERR_INTERNAL;
            goto done;
        }
        bind_cstr(&s, 1, code_hash);
        if (g_sql.step(s.stmt) == SQLITE_ROW) {
            found = 1;
            col_text(&s, 0, user_id, sizeof(user_id));
            expires_at = col_i64(&s, 1);
            used = !col_is_null(&s, 2);
            col_text(&s, 3, role, sizeof(role));
            {
                char status[32];
                col_text(&s, 4, status, sizeof(status));
                user_active = strcmp(status, "active") == 0;
            }
        }
        stmt_finalize(&s);
        if (!found || used || now >= expires_at || !user_active) {
            tx_rollback(st);
            rc = ST_ERR_ENROLL;
            goto done;
        }

        memcpy(device_id, "dev_", 4);
        random_token_hex(device_id + 4);
        if (!stmt_prepare(st, &s, "UPDATE enrollment_codes SET used_at = ?, used_device_id = ? WHERE code_hash = ? AND used_at IS NULL")) {
            tx_rollback(st);
            rc = ST_ERR_INTERNAL;
            goto done;
        }
        bind_i64(&s, 1, now);
        bind_cstr(&s, 2, device_id);
        bind_cstr(&s, 3, code_hash);
        if (g_sql.step(s.stmt) != SQLITE_DONE) {
            stmt_finalize(&s);
            tx_rollback(st);
            rc = ST_ERR_INTERNAL;
            goto done;
        }
        stmt_finalize(&s);
        if (g_sql.changes((sqlite3 *)st->db) != 1) {
            tx_rollback(st);
            rc = ST_ERR_ENROLL;
            goto done;
        }

        {
            char secret_hash[65];
            hash_secret_hex(secret, secret_len, secret_hash);
            if (!stmt_prepare(st, &s,
                              "INSERT INTO devices(device_id, user_id, secret_hash, label, status, created_at) "
                              "VALUES (?, ?, ?, ?, 'active', ?)")) {
                tx_rollback(st);
                rc = ST_ERR_INTERNAL;
                goto done;
            }
            bind_cstr(&s, 1, device_id);
            bind_cstr(&s, 2, user_id);
            bind_cstr(&s, 3, secret_hash);
            bind_text(&s, 4, label + ls, ll);
            bind_i64(&s, 5, now);
            if (g_sql.step(s.stmt) != SQLITE_DONE) {
                stmt_finalize(&s);
                tx_rollback(st);
                rc = ST_ERR_INTERNAL;
                goto done;
            }
            stmt_finalize(&s);
        }
        if (!audit_insert(st, now, "device.enrolled", device_id, "") || !tx_commit(st)) {
            tx_rollback(st);
            rc = ST_ERR_INTERNAL;
            goto done;
        }
        strcpy(out->device_id, device_id);
        strcpy(out->user_id, user_id);
        strcpy(out->role, role);
        out->iat = now;
        rc = ST_OK;
    }
done:
    LeaveCriticalSection(&st->lock);
    return rc;
}

static int device_id_valid(const char *s)
{
    size_t n = strlen(s);
    if (n != 28 || memcmp(s, "dev_", 4) != 0) return 0;
    for (size_t i = 4; i < n; i++) {
        char c = s[i];
        if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return 0;
    }
    return 1;
}

int store_identify(Store *st, const char *device_id, const char *secret, Identity *out)
{
    int found = 0;
    size_t secret_len;
    char secret_hash[65];
    memset(out, 0, sizeof(*out));
    if (!device_id || !device_id_valid(device_id)) return 0;
    if (!secret) return 0;
    secret_len = strlen(secret);
    {
        size_t cp = utf8_count(secret, secret_len);
        if (cp < 32 || cp > 256) return 0;
    }
    hash_secret_hex(secret, secret_len, secret_hash);
    EnterCriticalSection(&st->lock);
    {
        Stmt s;
        if (stmt_prepare(st, &s,
                         "SELECT d.device_id, d.user_id, d.secret_hash, d.status, d.revoke_reason, u.role, u.status, u.org "
                         "FROM devices d JOIN users u ON u.user_id = d.user_id WHERE d.device_id = ?")) {
            bind_cstr(&s, 1, device_id);
            if (g_sql.step(s.stmt) == SQLITE_ROW) {
                char stored_hash[80];
                char device_status[32];
                char user_status[32];
                col_text(&s, 0, out->device_id, sizeof(out->device_id));
                col_text(&s, 1, out->user_id, sizeof(out->user_id));
                col_text(&s, 2, stored_hash, sizeof(stored_hash));
                col_text(&s, 3, device_status, sizeof(device_status));
                col_text(&s, 4, out->reason, sizeof(out->reason));
                col_text(&s, 5, out->role, sizeof(out->role));
                col_text(&s, 6, user_status, sizeof(user_status));
                col_text(&s, 7, out->org, sizeof(out->org));
                if (ct_equal(stored_hash, strlen(stored_hash), secret_hash, strlen(secret_hash))) {
                    int device_active = strcmp(device_status, "active") == 0;
                    int user_active = strcmp(user_status, "active") == 0;
                    out->active = device_active && user_active;
                    if (out->active) {
                        out->reason[0] = '\0';
                    } else if (!device_active) {
                        strcpy(out->reason, "device-revoked");
                    } else {
                        strcpy(out->reason, "user-disabled");
                    }
                    found = 1;
                }
            }
            stmt_finalize(&s);
        }
    }
    LeaveCriticalSection(&st->lock);
    return found;
}

int store_license_identity(Store *st, const char *device_id, const char *user_id,
                           const char *role, LicenseIdentity *out)
{
    int ok = 0;
    memset(out, 0, sizeof(*out));
    if (!device_id || !device_id_valid(device_id)) return 0;
    if (!user_id || !role) return 0;
    EnterCriticalSection(&st->lock);
    {
        Stmt s;
        if (stmt_prepare(st, &s,
                         "SELECT d.device_id, d.user_id, d.status, d.revoke_reason, u.login, u.role, u.status, u.org "
                         "FROM devices d JOIN users u ON u.user_id = d.user_id WHERE d.device_id = ?")) {
            bind_cstr(&s, 1, device_id);
            if (g_sql.step(s.stmt) == SQLITE_ROW) {
                char device_status[32];
                char user_status[32];
                col_text(&s, 1, out->user_id, sizeof(out->user_id));
                col_text(&s, 2, device_status, sizeof(device_status));
                col_text(&s, 3, out->reason, sizeof(out->reason));
                col_text(&s, 4, out->login, sizeof(out->login));
                col_text(&s, 5, out->role, sizeof(out->role));
                col_text(&s, 6, user_status, sizeof(user_status));
                col_text(&s, 7, out->org, sizeof(out->org));
                if (strcmp(out->user_id, user_id) == 0 && strcmp(out->role, role) == 0) {
                    int device_active = strcmp(device_status, "active") == 0;
                    int user_active = strcmp(user_status, "active") == 0;
                    out->active = device_active && user_active;
                    if (out->active) {
                        out->reason[0] = '\0';
                    } else if (!device_active) {
                        if (out->reason[0] == '\0') strcpy(out->reason, "device-revoked");
                    } else {
                        strcpy(out->reason, "user-disabled");
                    }
                    ok = 1;
                }
            }
            stmt_finalize(&s);
        }
    }
    LeaveCriticalSection(&st->lock);
    return ok;
}

int store_login_role(Store *st, const char *login, char *role, size_t cap)
{
    int found = 0;
    if (!login || !role || cap == 0) return 0;
    role[0] = '\0';
    EnterCriticalSection(&st->lock);
    {
        Stmt s;
        if (stmt_prepare(st, &s, "SELECT role FROM users WHERE login = ?")) {
            bind_cstr(&s, 1, login);
            if (g_sql.step(s.stmt) == SQLITE_ROW) {
                col_text(&s, 0, role, cap);
                found = 1;
            }
            stmt_finalize(&s);
        }
    }
    LeaveCriticalSection(&st->lock);
    return found;
}

int store_login_identity(Store *st, const char *login, char *role, size_t role_cap,
                         char *org, size_t org_cap)
{
    int found = 0;
    if (!login || !role || role_cap == 0 || !org || org_cap == 0) return 0;
    role[0] = '\0';
    org[0] = '\0';
    EnterCriticalSection(&st->lock);
    {
        Stmt s;
        if (stmt_prepare(st, &s, "SELECT role, org FROM users WHERE login = ?")) {
            bind_cstr(&s, 1, login);
            if (g_sql.step(s.stmt) == SQLITE_ROW) {
                col_text(&s, 0, role, role_cap);
                col_text(&s, 1, org, org_cap);
                found = 1;
            }
            stmt_finalize(&s);
        }
    }
    LeaveCriticalSection(&st->lock);
    return found;
}

int store_touch_device(Store *st, const char *device_id, int64_t now)
{
    int ok = 0;
    EnterCriticalSection(&st->lock);
    if (tx_begin(st)) {
        Stmt s;
        if (stmt_prepare(st, &s, "UPDATE devices SET last_seen_at = ? WHERE device_id = ?")) {
            bind_i64(&s, 1, now);
            bind_cstr(&s, 2, device_id);
            ok = g_sql.step(s.stmt) == SQLITE_DONE;
            stmt_finalize(&s);
        }
        if (!ok || !tx_commit(st)) {
            tx_rollback(st);
            ok = 0;
        }
    }
    LeaveCriticalSection(&st->lock);
    return ok;
}

int store_revoke(Store *st, const char *target_type, size_t ttype_len, const char *target_id,
                 size_t tid_len, const char *reason, size_t reason_len, int64_t now,
                 int64_t *out_epoch)
{
    int rc = ST_ERR_AUTHORITY;
    int is_device;
    if (!(ttype_len == 6 && memcmp(target_type, "device", 6) == 0) &&
        !(ttype_len == 4 && memcmp(target_type, "user", 4) == 0)) {
        return ST_ERR_AUTHORITY;
    }
    is_device = (ttype_len == 6);
    {
        size_t cp = utf8_count(target_id, tid_len);
        if (cp < 1 || cp > 80) return ST_ERR_AUTHORITY;
    }
    if (utf8_count(reason, reason_len) > 200) return ST_ERR_AUTHORITY;
    {
        char tid[512];
        char rsn[1024];
        if (tid_len >= sizeof(tid) || reason_len >= sizeof(rsn)) return ST_ERR_AUTHORITY;
        memcpy(tid, target_id, tid_len);
        tid[tid_len] = '\0';
        memcpy(rsn, reason, reason_len);
        rsn[reason_len] = '\0';

        EnterCriticalSection(&st->lock);
        if (!tx_begin(st)) {
            rc = ST_ERR_INTERNAL;
            goto done;
        }
        {
            int found = 0, changed = 0;
            Stmt s;
            const char *select_sql = is_device ? "SELECT status FROM devices WHERE device_id = ?"
                                               : "SELECT status FROM users WHERE user_id = ?";
            if (!stmt_prepare(st, &s, select_sql)) {
                tx_rollback(st);
                rc = ST_ERR_INTERNAL;
                goto done;
            }
            bind_cstr(&s, 1, tid);
            if (g_sql.step(s.stmt) == SQLITE_ROW) {
                char status[32];
                found = 1;
                col_text(&s, 0, status, sizeof(status));
                changed = strcmp(status, "active") == 0;
            }
            stmt_finalize(&s);
            if (!found) {
                tx_rollback(st);
                rc = ST_ERR_IDENTITY;
                goto done;
            }
            if (changed) {
                if (is_device) {
                    if (!stmt_prepare(st, &s, "UPDATE devices SET status = 'revoked', revoked_at = ?, revoke_reason = ? WHERE device_id = ?")) {
                        tx_rollback(st);
                        rc = ST_ERR_INTERNAL;
                        goto done;
                    }
                    bind_i64(&s, 1, now);
                    bind_cstr(&s, 2, rsn);
                    bind_cstr(&s, 3, tid);
                    if (g_sql.step(s.stmt) != SQLITE_DONE) {
                        stmt_finalize(&s);
                        tx_rollback(st);
                        rc = ST_ERR_INTERNAL;
                        goto done;
                    }
                    stmt_finalize(&s);
                } else {
                    if (!stmt_prepare(st, &s, "UPDATE users SET status = 'disabled' WHERE user_id = ?")) {
                        tx_rollback(st);
                        rc = ST_ERR_INTERNAL;
                        goto done;
                    }
                    bind_cstr(&s, 1, tid);
                    if (g_sql.step(s.stmt) != SQLITE_DONE) {
                        stmt_finalize(&s);
                        tx_rollback(st);
                        rc = ST_ERR_INTERNAL;
                        goto done;
                    }
                    stmt_finalize(&s);
                    if (!stmt_prepare(st, &s, "UPDATE devices SET status = 'revoked', revoked_at = ?, revoke_reason = ? WHERE user_id = ? AND status = 'active'")) {
                        tx_rollback(st);
                        rc = ST_ERR_INTERNAL;
                        goto done;
                    }
                    bind_i64(&s, 1, now);
                    bind_cstr(&s, 2, rsn);
                    bind_cstr(&s, 3, tid);
                    if (g_sql.step(s.stmt) != SQLITE_DONE) {
                        stmt_finalize(&s);
                        tx_rollback(st);
                        rc = ST_ERR_INTERNAL;
                        goto done;
                    }
                    stmt_finalize(&s);
                }
            }
            {
                int64_t current = 0, epoch;
                if (!stmt_prepare(st, &s, "SELECT value FROM meta WHERE key = 'revocation_epoch'")) {
                    tx_rollback(st);
                    rc = ST_ERR_INTERNAL;
                    goto done;
                }
                if (g_sql.step(s.stmt) == SQLITE_ROW) {
                    char buf[32];
                    col_text(&s, 0, buf, sizeof(buf));
                    current = strtoll(buf, NULL, 10);
                }
                stmt_finalize(&s);
                if (!changed) {
                    if (!tx_commit(st)) {
                        tx_rollback(st);
                        rc = ST_ERR_INTERNAL;
                        goto done;
                    }
                    *out_epoch = current;
                    rc = ST_OK;
                    goto done;
                }
                epoch = current + 1;
                {
                    char epoch_text[32];
                    snprintf(epoch_text, sizeof(epoch_text), "%lld", (long long)epoch);
                    if (!stmt_prepare(st, &s, "UPDATE meta SET value = ? WHERE key = 'revocation_epoch'")) {
                        tx_rollback(st);
                        rc = ST_ERR_INTERNAL;
                        goto done;
                    }
                    bind_cstr(&s, 1, epoch_text);
                    if (g_sql.step(s.stmt) != SQLITE_DONE) {
                        stmt_finalize(&s);
                        tx_rollback(st);
                        rc = ST_ERR_INTERNAL;
                        goto done;
                    }
                    stmt_finalize(&s);
                }
                if (!stmt_prepare(st, &s, "INSERT INTO revocations(epoch, target_type, target_id, reason, created_at) VALUES (?, ?, ?, ?, ?)")) {
                    tx_rollback(st);
                    rc = ST_ERR_INTERNAL;
                    goto done;
                }
                bind_i64(&s, 1, epoch);
                bind_text(&s, 2, target_type, ttype_len);
                bind_cstr(&s, 3, tid);
                bind_cstr(&s, 4, rsn);
                bind_i64(&s, 5, now);
                if (g_sql.step(s.stmt) != SQLITE_DONE) {
                    stmt_finalize(&s);
                    tx_rollback(st);
                    rc = ST_ERR_INTERNAL;
                    goto done;
                }
                stmt_finalize(&s);
                if (!audit_insert(st, now, "revoked", tid, is_device ? "device" : "user") || !tx_commit(st)) {
                    tx_rollback(st);
                    rc = ST_ERR_INTERNAL;
                    goto done;
                }
                *out_epoch = epoch;
                rc = ST_OK;
            }
        }
done:
        LeaveCriticalSection(&st->lock);
    }
    return rc;
}

int store_list_users(Store *st, int64_t now, Buf *out_json)
{
    int rc = ST_OK;
    (void)now;
    EnterCriticalSection(&st->lock);
    {
        Stmt users;
        int first_user = 1;
        buf_puts(out_json, "{\"users\":[");
        if (!stmt_prepare(st, &users,
                          "SELECT user_id, login, role, status, created_at, org FROM users "
                          "ORDER BY created_at, user_id")) {
            rc = ST_ERR_INTERNAL;
            goto done;
        }
        while (g_sql.step(users.stmt) == SQLITE_ROW) {
            char user_id[64], login[300], role[32], status[32], org[80];
            int64_t created_at;
            Stmt devices;
            int first_device = 1;
            col_text(&users, 0, user_id, sizeof(user_id));
            col_text(&users, 1, login, sizeof(login));
            col_text(&users, 2, role, sizeof(role));
            col_text(&users, 3, status, sizeof(status));
            created_at = col_i64(&users, 4);
            col_text(&users, 5, org, sizeof(org));
            if (!first_user) buf_putc(out_json, ',');
            first_user = 0;
            buf_puts(out_json, "{\"userId\":");
            buf_json_str(out_json, user_id, strlen(user_id));
            buf_puts(out_json, ",\"login\":");
            buf_json_str(out_json, login, strlen(login));
            buf_puts(out_json, ",\"role\":");
            buf_json_str(out_json, role, strlen(role));
            buf_puts(out_json, ",\"status\":");
            buf_json_str(out_json, status, strlen(status));
            buf_puts(out_json, ",\"createdAt\":");
            buf_i64(out_json, created_at);
            buf_puts(out_json, ",\"org\":");
            buf_json_str(out_json, org, strlen(org));
            buf_puts(out_json, ",\"devices\":[");
            if (stmt_prepare(st, &devices,
                             "SELECT device_id, label, status, created_at, last_seen_at, revoke_reason "
                             "FROM devices WHERE user_id = ? ORDER BY created_at, device_id")) {
                bind_cstr(&devices, 1, user_id);
                while (g_sql.step(devices.stmt) == SQLITE_ROW) {
                    char device_id[64], label[300], dstatus[32], reason[256];
                    int64_t dcreated, last_seen;
                    int has_last_seen;
                    col_text(&devices, 0, device_id, sizeof(device_id));
                    col_text(&devices, 1, label, sizeof(label));
                    col_text(&devices, 2, dstatus, sizeof(dstatus));
                    dcreated = col_i64(&devices, 3);
                    has_last_seen = !col_is_null(&devices, 4);
                    last_seen = has_last_seen ? col_i64(&devices, 4) : 0;
                    if (col_is_null(&devices, 5)) reason[0] = '\0';
                    else col_text(&devices, 5, reason, sizeof(reason));
                    if (!first_device) buf_putc(out_json, ',');
                    first_device = 0;
                    buf_puts(out_json, "{\"deviceId\":");
                    buf_json_str(out_json, device_id, strlen(device_id));
                    buf_puts(out_json, ",\"label\":");
                    buf_json_str(out_json, label, strlen(label));
                    buf_puts(out_json, ",\"status\":");
                    buf_json_str(out_json, dstatus, strlen(dstatus));
                    buf_puts(out_json, ",\"createdAt\":");
                    buf_i64(out_json, dcreated);
                    buf_puts(out_json, ",\"lastSeenAt\":");
                    if (has_last_seen) buf_i64(out_json, last_seen);
                    else buf_puts(out_json, "null");
                    buf_puts(out_json, ",\"revokeReason\":");
                    buf_json_str(out_json, reason, strlen(reason));
                    buf_putc(out_json, '}');
                }
                stmt_finalize(&devices);
            }
            buf_puts(out_json, "]}");
        }
        stmt_finalize(&users);
        buf_puts(out_json, "]}");
    }
done:
    LeaveCriticalSection(&st->lock);
    return rc;
}

/* ---------- admin token (stored as salted SHA-256 in meta, never plaintext) ---------- */

int store_set_admin_token(Store *st, const char *token, size_t token_len, int64_t now,
                         const char *source)
{
    unsigned char salt[16], digest[32];
    char salt_hex[33], hash_hex[65], value[128];
    int ok = 0;
    if (!token || token_len < 16 || token_len > 256) return 0;
    random_bytes(salt, sizeof(salt));
    if (!sha256_parts(salt, sizeof(salt), token, token_len, NULL, 0, digest)) return 0;
    hex_lower(salt, sizeof(salt), salt_hex);
    hex_lower(digest, sizeof(digest), hash_hex);
    snprintf(value, sizeof(value), "v1:%s:%s", salt_hex, hash_hex);
    EnterCriticalSection(&st->lock);
    if (tx_begin(st)) {
        Stmt s;
        if (stmt_prepare(st, &s, "INSERT OR REPLACE INTO meta(key, value) VALUES('admin_token_hash', ?)")) {
            bind_cstr(&s, 1, value);
            ok = g_sql.step(s.stmt) == SQLITE_DONE;
            stmt_finalize(&s);
        }
        if (ok && !audit_insert(st, now, "admin_token", source ? source : "unknown", "updated")) ok = 0;
        if (!ok || !tx_commit(st)) {
            tx_rollback(st);
            ok = 0;
        }
    }
    LeaveCriticalSection(&st->lock);
    return ok;
}

int store_get_admin_token_hash(Store *st, char *out, size_t cap)
{
    int found = 0;
    if (!out || cap < 128) return 0;
    out[0] = '\0';
    EnterCriticalSection(&st->lock);
    {
        Stmt s;
        if (stmt_prepare(st, &s, "SELECT value FROM meta WHERE key = 'admin_token_hash'")) {
            if (g_sql.step(s.stmt) == SQLITE_ROW) {
                char buf[160];
                if (col_text(&s, 0, buf, sizeof(buf)) > 0) {
                    snprintf(out, cap, "%s", buf);
                    found = 1;
                }
            }
            stmt_finalize(&s);
        }
    }
    LeaveCriticalSection(&st->lock);
    return found;
}

static int hex_nibble(char c)
{
    if (c >= '0' && c <= '9') return c - '0';
    if (c >= 'a' && c <= 'f') return c - 'a' + 10;
    return -1;
}

int store_verify_admin_token(const char *stored, const char *token)
{
    unsigned char salt[16], digest[32];
    char hex[65];
    if (!stored || !token) return 0;
    if (strlen(stored) != 100 || memcmp(stored, "v1:", 3) != 0 || stored[35] != ':') return 0;
    for (int i = 0; i < 16; i++) {
        int hi = hex_nibble(stored[3 + 2 * i]);
        int lo = hex_nibble(stored[4 + 2 * i]);
        if (hi < 0 || lo < 0) return 0;
        salt[i] = (unsigned char)((hi << 4) | lo);
    }
    for (int i = 0; i < 64; i++) {
        if (hex_nibble(stored[36 + i]) < 0) return 0;
    }
    if (!sha256_parts(salt, sizeof(salt), token, strlen(token), NULL, 0, digest)) return 0;
    hex_lower(digest, sizeof(digest), hex);
    return ct_equal(stored + 36, 64, hex, 64);
}
