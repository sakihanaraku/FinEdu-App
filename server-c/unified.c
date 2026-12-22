/* FinEdu unified server (C build, MinGW-w64).
 *
 * One process and one port expose both services:
 *   - online authority routes (health, admin, v1) from server-c/authority/
 *   - sharing platform routes under /sharing/v1 from sharing/
 *
 * Sharing requests authenticate with the short-lived Ed25519 online access token
 * issued by this same server's POST /v1/device/authorize, sent as
 * "Authorization: Bearer <accessToken>". The long-lived offline license is not
 * accepted. Every request re-validates the token signature, issuer, expiry, the
 * device/user status (revocations take effect immediately), the role and the
 * organisation's sharing space.
 *
 *   finedu_server_c.exe keygen --out signing-key.json
 *   finedu_server_c.exe admin-token --db authority.sqlite3 [--token VALUE]
 *   finedu_server_c.exe serve --db authority.sqlite3 --key signing-key.json --root storage-root --port 8787
 *
 * The admin token is stored in the database as a salted SHA-256 hash only. When no
 * token is supplied via FINEDU_AUTHORITY_ADMIN_TOKEN, the stored hash is used and a
 * random token is generated (and printed once) on the very first start.
 */
#define _WIN32_WINNT 0x0601
#include <winsock2.h>
#include <ws2tcpip.h>
#include <shellapi.h>

#include "util.h"
#include "crypto.h"
#include "sharing.h"
#include "server_api.h"
#include "authority_glue.h"

#include <stdio.h>
#include <stdlib.h>
#include <string.h>

extern int sqlite3_initialize(void);

typedef struct {
    UniAuthority *authority;
    SharingService service;
    ServerCtx *sharing;
    volatile LONG active_connections;
    int max_connections;
} UnifiedCtx;

typedef struct {
    UnifiedCtx *ctx;
    SOCKET sock;
} UniConn;

static int verify_access_cb(void *vctx, const char *token, size_t token_len,
                            char **out_user, const char **out_role, char **out_space)
{
    UnifiedCtx *u = (UnifiedCtx *)vctx;
    return uni_authority_verify_access(u->authority, token, token_len, out_user, out_role, out_space);
}

/* Stored sharing metadata is trusted for serving only when its owner exists in
   the authority database with the recorded role and its sharing space matches
   the user's organisation. Verification failures keep the files on disk (not
   served) instead of deleting them. */
static int verify_owner_cb(void *vctx, const char *owner, size_t owner_len,
                           const char *role, const char *space)
{
    UnifiedCtx *u = (UnifiedCtx *)vctx;
    char db_role[16], db_space[96];
    if (!uni_authority_login_identity(u->authority, owner, owner_len, db_role, sizeof(db_role),
                                      db_space, sizeof(db_space))) return 0;
    return strcmp(db_role, role) == 0 && strcmp(db_space, space) == 0;
}

static DWORD WINAPI cleanup_thread(LPVOID param)
{
    UnifiedCtx *u = (UnifiedCtx *)param;
    for (;;) {
        Sleep(60000);
        EnterCriticalSection(&u->service.lock);
        sharing_cleanup_locked(&u->service, monotonic_seconds());
        LeaveCriticalSection(&u->service.lock);
    }
    return 0;
}

/* Peek at the request line to decide whether the sharing or the authority
   handler owns this connection. Does not consume any bytes. */
static int route_is_sharing(SOCKET s)
{
    char buf[2048];
    for (int attempt = 0; attempt < 400; attempt++) {
        int n = recv(s, buf, (int)sizeof(buf), MSG_PEEK);
        int line_end = -1;
        int i, start, plen;
        if (n <= 0) return 0;
        for (i = 0; i + 1 < n; i++) {
            if (buf[i] == '\r' && buf[i + 1] == '\n') {
                line_end = i;
                break;
            }
        }
        if (line_end < 0) {
            if (n < (int)sizeof(buf)) {
                Sleep(2);
                continue;
            }
            line_end = n;
        }
        i = 0;
        while (i < line_end && buf[i] != ' ') i++;
        while (i < line_end && buf[i] == ' ') i++;
        start = i;
        while (i < line_end && buf[i] != ' ' && buf[i] != '\r') i++;
        plen = i - start;
        return plen >= 11 && memcmp(buf + start, "/sharing/v1", 11) == 0 &&
               (plen == 11 || buf[start + 11] == '/');
    }
    return 0;
}

static const char BUSY_RESPONSE[] =
    "HTTP/1.1 503 Service Unavailable\r\n"
    "Content-Type: application/json; charset=utf-8\r\n"
    "Content-Length: 46\r\n"
    "Retry-After: 1\r\n"
    "Cache-Control: no-store\r\n"
    "Connection: close\r\n\r\n"
    "{\"detail\":\"服务暂时不可用，请稍后重试。\"}";

/* Send a response to a connection we will not read and close it without
   resetting the TCP stream (drain unread client bytes after half-close). */
static void send_busy_and_close(SOCKET s)
{
    DWORD short_timeout = 200;
    send(s, BUSY_RESPONSE, (int)(sizeof(BUSY_RESPONSE) - 1), 0);
    shutdown(s, SD_SEND);
    setsockopt(s, SOL_SOCKET, SO_RCVTIMEO, (const char *)&short_timeout, sizeof(short_timeout));
    for (;;) {
        char sink[2048];
        int r = recv(s, sink, (int)sizeof(sink), 0);
        if (r <= 0) break;
    }
    closesocket(s);
}

static DWORD WINAPI conn_thread(LPVOID param)
{
    UniConn *a = (UniConn *)param;
    UnifiedCtx *u = a->ctx;
    SOCKET s = a->sock;
    free(a);
    if (route_is_sharing(s)) {
        server_handle_socket(u->sharing, (void *)(uintptr_t)s);
    } else {
        uni_authority_handle_socket(u->authority, (void *)(uintptr_t)s);
    }
    InterlockedDecrement(&u->active_connections);
    return 0;
}

/* ---------- CLI helpers ---------- */

static void print_error(const char *msg)
{
    fputs("error: ", stderr);
    fputs(msg, stderr);
    fputs("\n", stderr);
    fflush(stderr);
}

static void print_usage(FILE *fp)
{
    fputs("FinEdu unified server (C build): authority service + sharing platform\n"
          "\n"
          "Usage:\n"
          "  finedu_server_c.exe keygen --out <key-file>\n"
          "  finedu_server_c.exe serve --db <sqlite> --key <key-file> --root <storage-root>\n"
          "                            [--host ADDR] [--port N] [--issuer NAME]\n"
          "  finedu_server_c.exe --help\n"
          "\n"
          "serve options:\n"
          "  --db PATH      authority database (default: FINEDU_AUTHORITY_DB)\n"
          "  --key PATH     signing key file created by keygen\n"
          "  --root PATH    sharing storage root; resources live under <root>\\sharing\n"
          "  --host ADDR    bind IPv4 address (default 127.0.0.1)\n"
          "  --port N       listen port (default 8787)\n"
          "  --issuer NAME  issuer identifier written into signed tokens (default finedu-authority)\n"
          "  --access-ttl N online access token lifetime in seconds, 1-86400 (default 900)\n"
          "  --max-connections N  maximum simultaneous client connections, 1-1024 (default 64);\n"
          "                       excess connections get 503 immediately\n"
          "  --max-published-bytes N  published capacity per sharing space (default 2147483648)\n"
          "  --max-pending-bytes N    global pending-upload capacity (default 536870912)\n"
           "  --min-free-bytes N       disk headroom kept free under the storage root (default 67108864)\n"
           "  --allow-insecure-http    allow plaintext HTTP on a non-loopback bind address;\n"
           "                           for isolated testing only, never use for public deployment\n"
           "  --proxy-headers accepted for compatibility, ignored\n"
          "\n"
          "Admin token: stored in the database as a salted SHA-256 hash and is the only\n"
          "  credential used for /admin/*. FINEDU_AUTHORITY_ADMIN_TOKEN (>= 16 chars) only\n"
          "  initializes an empty database; when a hash already exists the variable is\n"
          "  ignored and never overwrites or revives rotated tokens. Without either, a\n"
          "  random token is generated and printed once on the first start. Rotate with\n"
          "  `admin-token --db PATH [--token VALUE]`; the running server checks the\n"
          "  database per request, so no restart is needed.\n"
          "\n"
          "Environment: FINEDU_AUTHORITY_ADMIN_TOKEN, FINEDU_AUTHORITY_DB, FINEDU_SERVER_ROOT,\n"
          "  FINEDU_SERVER_PORT, SQLITE3_DLL\n",
          fp);
}

static wchar_t *env_get_w(const wchar_t *name, int *present)
{
    SetLastError(0);
    DWORD n = GetEnvironmentVariableW(name, NULL, 0);
    if (n == 0) {
        *present = (GetLastError() != ERROR_ENVVAR_NOT_FOUND);
        return xwcsdup(L"");
    }
    wchar_t *buf = (wchar_t *)xmalloc(((size_t)n + 1) * sizeof(wchar_t));
    DWORD got = GetEnvironmentVariableW(name, buf, n + 1);
    if (got == 0) {
        free(buf);
        *present = 1;
        return xwcsdup(L"");
    }
    *present = 1;
    return buf;
}

static wchar_t *expand_user_w(const wchar_t *p)
{
    if (!(p[0] == L'~' && (p[1] == 0 || p[1] == L'\\' || p[1] == L'/'))) return xwcsdup(p);
    int present = 0;
    wchar_t *home = env_get_w(L"USERPROFILE", &present);
    if (!present || home[0] == 0) {
        free(home);
        home = env_get_w(L"HOME", &present);
    }
    if (!present || home[0] == 0) {
        free(home);
        return xwcsdup(p);
    }
    size_t hl = wcslen(home), rl = wcslen(p + 1);
    wchar_t *out = (wchar_t *)xmalloc((hl + rl + 1) * sizeof(wchar_t));
    memcpy(out, home, hl * sizeof(wchar_t));
    memcpy(out + hl, p + 1, (rl + 1) * sizeof(wchar_t));
    free(home);
    return out;
}

static int parse_port_text(const char *text, int *out)
{
    long v;
    char *end = NULL;
    if (!text || !text[0]) return 0;
    v = strtol(text, &end, 10);
    if (!end || *end != '\0' || v < 1 || v > 65535) return 0;
    *out = (int)v;
    return 1;
}

static int is_loopback_ipv4(const struct in_addr *addr)
{
    uint32_t host_order;
    if (!addr) return 0;
    host_order = ntohl(addr->s_addr);
    return (host_order >> 24) == 127U;
}

static int cmd_keygen(int argc, char **argv)
{
    const char *out = NULL;
    char err[256];
    int i;
    if (argc != 2) {
        print_error("usage: keygen --out <key-file>");
        return 2;
    }
    for (i = 0; i < argc; i++) {
        if (strcmp(argv[i], "--out") == 0 && i + 1 < argc) {
            out = argv[++i];
        } else if (strncmp(argv[i], "--out=", 6) == 0) {
            out = argv[i] + 6;
        } else {
            char msg[256];
            snprintf(msg, sizeof(msg), "unknown argument: %s", argv[i]);
            print_error(msg);
            return 2;
        }
    }
    if (!out || !out[0]) {
        print_error("keygen requires --out <key-file>");
        return 2;
    }
    if (!uni_authority_keygen(out, err, sizeof(err))) {
        print_error(err);
        return 1;
    }
    return 0;
}

static int cmd_admin_token(int argc, char **argv)
{
    const char *db = NULL;
    const char *explicit_token = NULL;
    char *token = NULL;
    char err[256];
    int i;
    for (i = 0; i < argc; i++) {
        const char *arg = argv[i];
        if (strcmp(arg, "--db") == 0 && i + 1 < argc) {
            db = argv[++i];
        } else if (strncmp(arg, "--db=", 5) == 0) {
            db = arg + 5;
        } else if (strcmp(arg, "--token") == 0 && i + 1 < argc) {
            explicit_token = argv[++i];
        } else if (strncmp(arg, "--token=", 8) == 0) {
            explicit_token = arg + 8;
        } else {
            char msg[256];
            snprintf(msg, sizeof(msg), "unknown argument: %s", arg);
            print_error(msg);
            return 2;
        }
    }
    if (!db || !db[0]) db = getenv("FINEDU_AUTHORITY_DB");
    if (!db || !db[0]) {
        print_error("admin-token requires --db <sqlite>");
        return 2;
    }
    if (!uni_authority_set_admin_token(db, explicit_token, &token, err, sizeof(err))) {
        print_error(err);
        return 1;
    }
    printf("Admin token: %s\n", token ? token : "");
    printf("Only its salted hash is stored in the database; keep the token safe.\n");
    free(token);
    return 0;
}

static int cmd_serve(int argc, char **argv)
{
    const char *db = NULL, *key = NULL, *root = NULL, *issuer = "finedu-authority";
    const char *host = "127.0.0.1";
    const char *port_text = NULL;
    const char *admin = getenv("FINEDU_AUTHORITY_ADMIN_TOKEN");
    char *generated_admin_token = NULL;
    int admin_source = UNI_ADMIN_DB;
    char errbuf[512];
    int port = 8787;
    int allow_insecure_http = 0;
    int i, present;
    const char *access_ttl_text = NULL, *max_conn_text = NULL, *max_pub_text = NULL;
    const char *max_pend_text = NULL, *min_free_text = NULL;
    int64_t access_ttl = 900;
    int max_connections = 64;
    uint64_t max_published_bytes = 2ULL * 1024ULL * 1024ULL * 1024ULL;
    uint64_t max_pending_bytes = 512ULL * 1024ULL * 1024ULL;
    uint64_t min_free_bytes = 64ULL * 1024ULL * 1024ULL;
    wchar_t *root_w = NULL;
    wchar_t *root_expanded = NULL;
    wchar_t *root_abs = NULL;
    wchar_t *target_dir = NULL;
    char *root_u8 = NULL, *db_u8 = NULL, *key_u8 = NULL;
    UnifiedCtx u;
    WSADATA wsa;
    SOCKET ls;
    struct sockaddr_in addr;

    for (i = 0; i < argc; i++) {
        const char *arg = argv[i];
        if (strcmp(arg, "--allow-insecure-http") == 0) {
            allow_insecure_http = 1;
            continue;
        }
        if (strcmp(arg, "--proxy-headers") == 0) continue;
        if (strcmp(arg, "--db") == 0) {
            if (++i >= argc) { print_error("--db requires a value"); return 2; }
            db = argv[i];
        } else if (strncmp(arg, "--db=", 5) == 0) {
            db = arg + 5;
        } else if (strcmp(arg, "--key") == 0) {
            if (++i >= argc) { print_error("--key requires a value"); return 2; }
            key = argv[i];
        } else if (strncmp(arg, "--key=", 6) == 0) {
            key = arg + 6;
        } else if (strcmp(arg, "--root") == 0) {
            if (++i >= argc) { print_error("--root requires a value"); return 2; }
            root = argv[i];
        } else if (strncmp(arg, "--root=", 7) == 0) {
            root = arg + 7;
        } else if (strcmp(arg, "--host") == 0) {
            if (++i >= argc) { print_error("--host requires a value"); return 2; }
            host = argv[i];
        } else if (strncmp(arg, "--host=", 7) == 0) {
            host = arg + 7;
        } else if (strcmp(arg, "--port") == 0) {
            if (++i >= argc) { print_error("--port requires a value"); return 2; }
            port_text = argv[i];
        } else if (strncmp(arg, "--port=", 7) == 0) {
            port_text = arg + 7;
        } else if (strcmp(arg, "--issuer") == 0) {
            if (++i >= argc) { print_error("--issuer requires a value"); return 2; }
            issuer = argv[i];
        } else if (strncmp(arg, "--issuer=", 9) == 0) {
            issuer = arg + 9;
        } else if (strcmp(arg, "--access-ttl") == 0) {
            if (++i >= argc) { print_error("--access-ttl requires a value"); return 2; }
            access_ttl_text = argv[i];
        } else if (strncmp(arg, "--access-ttl=", 13) == 0) {
            access_ttl_text = arg + 13;
        } else if (strcmp(arg, "--max-connections") == 0) {
            if (++i >= argc) { print_error("--max-connections requires a value"); return 2; }
            max_conn_text = argv[i];
        } else if (strncmp(arg, "--max-connections=", 18) == 0) {
            max_conn_text = arg + 18;
        } else if (strcmp(arg, "--max-published-bytes") == 0) {
            if (++i >= argc) { print_error("--max-published-bytes requires a value"); return 2; }
            max_pub_text = argv[i];
        } else if (strncmp(arg, "--max-published-bytes=", 22) == 0) {
            max_pub_text = arg + 22;
        } else if (strcmp(arg, "--max-pending-bytes") == 0) {
            if (++i >= argc) { print_error("--max-pending-bytes requires a value"); return 2; }
            max_pend_text = argv[i];
        } else if (strncmp(arg, "--max-pending-bytes=", 20) == 0) {
            max_pend_text = arg + 20;
        } else if (strcmp(arg, "--min-free-bytes") == 0) {
            if (++i >= argc) { print_error("--min-free-bytes requires a value"); return 2; }
            min_free_text = argv[i];
        } else if (strncmp(arg, "--min-free-bytes=", 17) == 0) {
            min_free_text = arg + 17;
        } else {
            char msg[512];
            snprintf(msg, sizeof(msg), "unknown argument: %s", arg);
            print_error(msg);
            return 2;
        }
    }

    if (!db || !db[0]) db = getenv("FINEDU_AUTHORITY_DB");
    if (!db || !db[0]) {
        print_error("--db is required (or set FINEDU_AUTHORITY_DB)");
        return 2;
    }
    if (!key || !key[0]) {
        print_error("--key is required");
        return 2;
    }
    if (!port_text) port_text = getenv("FINEDU_SERVER_PORT");
    if (port_text && port_text[0]) {
        if (!parse_port_text(port_text, &port)) {
            print_error("--port must be an integer between 1 and 65535");
            return 2;
        }
    }
    if (admin && admin[0] && strlen(admin) < 16) {
        print_error("FINEDU_AUTHORITY_ADMIN_TOKEN must be at least 16 characters");
        return 2;
    }
    if (admin && !admin[0]) admin = NULL;
    if (!access_ttl_text || !access_ttl_text[0]) access_ttl_text = getenv("FINEDU_ACCESS_TTL");
    if (access_ttl_text && access_ttl_text[0]) {
        char *end = NULL;
        long v = strtol(access_ttl_text, &end, 10);
        if (!end || *end != '\0' || v < 1 || v > 86400) {
            print_error("--access-ttl must be an integer between 1 and 86400");
            return 2;
        }
        access_ttl = (int64_t)v;
    }
    if (!max_conn_text || !max_conn_text[0]) max_conn_text = getenv("FINEDU_MAX_CONNECTIONS");
    if (max_conn_text && max_conn_text[0]) {
        char *end = NULL;
        long v = strtol(max_conn_text, &end, 10);
        if (!end || *end != '\0' || v < 1 || v > 1024) {
            print_error("--max-connections must be an integer between 1 and 1024");
            return 2;
        }
        max_connections = (int)v;
    }
    {
        struct { const char *text; const char *name; uint64_t min; uint64_t max; uint64_t *out; } nums[] = {
            { max_pub_text, "--max-published-bytes", 1, 1ULL << 40, &max_published_bytes },
            { max_pend_text, "--max-pending-bytes", 1, 1ULL << 40, &max_pending_bytes },
            { min_free_text, "--min-free-bytes", 0, 1ULL << 40, &min_free_bytes },
        };
        for (size_t k = 0; k < sizeof(nums) / sizeof(nums[0]); k++) {
            if (!nums[k].text || !nums[k].text[0]) continue;
            char *end = NULL;
            unsigned long long v = _strtoui64(nums[k].text, &end, 10);
            if (!end || *end != '\0' || v < nums[k].min || v > nums[k].max) {
                char msg[128];
                snprintf(msg, sizeof(msg), "%s is out of range", nums[k].name);
                print_error(msg);
                return 2;
            }
            *nums[k].out = (uint64_t)v;
        }
    }

    /* sharing storage root: default under %LOCALAPPDATA%\FinEduApp\unified-server */
    if (!root || !root[0]) root = getenv("FINEDU_SERVER_ROOT");
    if (root && root[0]) {
        int wn = MultiByteToWideChar(CP_UTF8, 0, root, -1, NULL, 0);
        if (wn <= 0) {
            print_error("invalid --root");
            return 2;
        }
        root_w = (wchar_t *)xmalloc((size_t)wn * sizeof(wchar_t));
        MultiByteToWideChar(CP_UTF8, 0, root, -1, root_w, wn);
    } else {
        wchar_t *local = env_get_w(L"LOCALAPPDATA", &present);
        if (!present || local[0] == 0) {
            free(local);
            local = xwcsdup(L".");
        }
        root_w = wcs_join(local, L"FinEduApp");
        {
            wchar_t *joined = wcs_join(root_w, L"unified-server");
            free(root_w);
            root_w = joined;
        }
        free(local);
    }
    root_expanded = expand_user_w(root_w);
    free(root_w);
    if (root_expanded[0] == 0) {
        print_error("invalid --root (empty path)");
        free(root_expanded);
        return 2;
    }
    root_abs = full_path_w(root_expanded);
    free(root_expanded);
    target_dir = wcs_join(root_abs, L"sharing");
    {
        wchar_t *target_real = NULL;
        wchar_t *local = env_get_w(L"LOCALAPPDATA", &present);
        wchar_t *app_dir, *real_sharing, *real_sharing_resolved = NULL;
        if (!realpath_win(target_dir, &target_real)) target_real = xwcsdup(target_dir);
        if (!present || local[0] == 0) {
            free(local);
            local = xwcsdup(L".");
        }
        app_dir = wcs_join(local, L"FinEduApp");
        real_sharing = wcs_join(app_dir, L"sharing");
        if (!realpath_win(real_sharing, &real_sharing_resolved)) real_sharing_resolved = xwcsdup(real_sharing);
        if (path_is_inside_or_equal(real_sharing_resolved, target_real)) {
            print_error("storage root must not be the real FinEdu sharing directory; choose another --root");
            free(target_real); free(real_sharing_resolved); free(real_sharing); free(app_dir); free(local);
            free(target_dir); free(root_abs);
            return 1;
        }
        free(target_real); free(real_sharing_resolved); free(real_sharing); free(app_dir); free(local);
    }
    root_u8 = wide_to_utf8(root_abs);
    db_u8 = xstrdup(db);
    key_u8 = xstrdup(key);

    memset(&u, 0, sizeof(u));
    u.authority = uni_authority_start(db_u8, key_u8, issuer, admin, &generated_admin_token,
                                      &admin_source, errbuf, sizeof(errbuf));
    if (!u.authority) {
        print_error(errbuf);
        free(root_u8); free(db_u8); free(key_u8); free(target_dir); free(root_abs);
        return 2;
    }

    uni_authority_set_access_ttl(u.authority, access_ttl);
    u.max_connections = max_connections;
    crypto_global_init();
    sqlite3_initialize();
    memset(&u.service, 0, sizeof(u.service));
    sharing_init(&u.service, target_dir);
    sharing_set_limits(&u.service, max_published_bytes, max_pending_bytes, min_free_bytes);
    sharing_set_external_identity(&u.service, verify_owner_cb, &u);
    sharing_load(&u.service);
    u.sharing = server_ctx_external(&u.service, verify_access_cb, &u);
    if (!u.sharing) {
        print_error("cannot initialize sharing context");
        uni_authority_stop(u.authority);
        free(root_u8); free(db_u8); free(key_u8); free(target_dir); free(root_abs);
        return 1;
    }

    if (WSAStartup(MAKEWORD(2, 2), &wsa) != 0) {
        print_error("Winsock initialization failed");
        uni_authority_stop(u.authority);
        free(root_u8); free(db_u8); free(key_u8); free(target_dir); free(root_abs);
        return 1;
    }
    if (_stricmp(host, "localhost") == 0) host = "127.0.0.1";
    ls = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
    if (ls == INVALID_SOCKET) {
        print_error("cannot create listening socket");
        WSACleanup();
        uni_authority_stop(u.authority);
        free(root_u8); free(db_u8); free(key_u8); free(target_dir); free(root_abs);
        return 1;
    }
    {
        BOOL exclusive = TRUE;
        setsockopt(ls, SOL_SOCKET, SO_EXCLUSIVEADDRUSE, (const char *)&exclusive, sizeof(exclusive));
    }
    memset(&addr, 0, sizeof(addr));
    addr.sin_family = AF_INET;
    addr.sin_port = htons((unsigned short)port);
    if (InetPtonA(AF_INET, host, &addr.sin_addr) != 1) {
        char msg[256];
        snprintf(msg, sizeof(msg), "invalid bind address: %s (IPv4 literal required)", host);
        print_error(msg);
        closesocket(ls); WSACleanup();
        uni_authority_stop(u.authority);
        free(root_u8); free(db_u8); free(key_u8); free(target_dir); free(root_abs);
        return 1;
    }
    if (!is_loopback_ipv4(&addr.sin_addr) && !allow_insecure_http) {
        print_error("refusing plaintext HTTP on a non-loopback address; terminate TLS in a reverse proxy or pass --allow-insecure-http only for isolated testing");
        closesocket(ls); WSACleanup();
        uni_authority_stop(u.authority);
        free(root_u8); free(db_u8); free(key_u8); free(target_dir); free(root_abs);
        return 1;
    }
    if (bind(ls, (struct sockaddr *)&addr, sizeof(addr)) != 0) {
        char msg[256];
        snprintf(msg, sizeof(msg), "cannot bind %s:%d (code %d)", host, port, WSAGetLastError());
        print_error(msg);
        closesocket(ls); WSACleanup();
        uni_authority_stop(u.authority);
        free(root_u8); free(db_u8); free(key_u8); free(target_dir); free(root_abs);
        return 1;
    }
    if (listen(ls, max_connections > 16 ? max_connections : 16) != 0) {
        char msg[256];
        snprintf(msg, sizeof(msg), "cannot listen on %s:%d (code %d)", host, port, WSAGetLastError());
        print_error(msg);
        closesocket(ls); WSACleanup();
        uni_authority_stop(u.authority);
        free(root_u8); free(db_u8); free(key_u8); free(target_dir); free(root_abs);
        return 1;
    }

    {
        HANDLE th = CreateThread(NULL, 0, cleanup_thread, &u, 0, NULL);
        if (th) CloseHandle(th);
    }

    printf("FinEdu unified server (C build, MinGW)\n");
    printf("  base URL      : http://%s:%d\n", host, port);
    printf("  authority API : http://%s:%d/{health,admin/*,v1/*}\n", host, port);
    printf("  sharing API   : http://%s:%d/sharing/v1\n", host, port);
    printf("  issuer        : %s\n", uni_authority_issuer(u.authority));
    printf("  key id        : %s\n", uni_authority_kid(u.authority));
    printf("  storage root  : %s\n", root_u8 ? root_u8 : "");
    printf("  limits        : max-connections=%d, max-published-bytes=%llu, max-pending-bytes=%llu, min-free-bytes=%llu\n",
           u.max_connections, (unsigned long long)max_published_bytes,
           (unsigned long long)max_pending_bytes, (unsigned long long)min_free_bytes);
    if (generated_admin_token) {
        printf("  admin token   : %s\n", generated_admin_token);
        printf("                  (generated once; only its salted hash is stored in the database)\n");
        free(generated_admin_token);
    } else if (admin_source == UNI_ADMIN_ENV_INIT) {
        printf("  admin token   : initialized from FINEDU_AUTHORITY_ADMIN_TOKEN (hash stored in database)\n");
    } else if (admin_source == UNI_ADMIN_ENV_IGNORED) {
        printf("  admin token   : stored in database (hash only); FINEDU_AUTHORITY_ADMIN_TOKEN ignored\n");
        printf("                  (use `admin-token` to rotate; the database hash is authoritative)\n");
    } else {
        printf("  admin token   : stored in the database (hash only)\n");
    }
    printf("  press Ctrl+C to stop\n");
    fflush(stdout);

    free(root_u8); free(db_u8); free(key_u8); free(target_dir); free(root_abs);

    for (;;) {
        SOCKET cs = accept(ls, NULL, NULL);
        UniConn *args;
        HANDLE th;
        if (cs == INVALID_SOCKET) {
            if (WSAGetLastError() == WSAEINTR) break;
            continue;
        }
        {
            DWORD tmo = 60000;
            setsockopt(cs, SOL_SOCKET, SO_RCVTIMEO, (const char *)&tmo, sizeof(tmo));
            setsockopt(cs, SOL_SOCKET, SO_SNDTIMEO, (const char *)&tmo, sizeof(tmo));
        }
        if (InterlockedIncrement(&u.active_connections) > u.max_connections) {
            /* Over the connection/worker cap: answer 503 immediately and do not
               spawn another thread, so a burst cannot exhaust threads or RAM. */
            InterlockedDecrement(&u.active_connections);
            send_busy_and_close(cs);
            continue;
        }
        args = (UniConn *)xmalloc(sizeof(UniConn));
        args->ctx = &u;
        args->sock = cs;
        th = CreateThread(NULL, 0, conn_thread, args, 0, NULL);
        if (th) {
            CloseHandle(th);
        } else {
            InterlockedDecrement(&u.active_connections);
            closesocket(cs);
            free(args);
        }
    }
    closesocket(ls);
    WSACleanup();
    return 0;
}

int main(int argc, char **argv)
{
    wchar_t **wargs;
    char **args;
    int wargc = 0, i, rc;
    (void)argc;
    (void)argv;
    SetConsoleOutputCP(CP_UTF8);
    SetConsoleCP(CP_UTF8);
    wargs = CommandLineToArgvW(GetCommandLineW(), &wargc);
    if (!wargs || wargc < 1) {
        print_error("cannot parse command line");
        return 1;
    }
    args = (char **)xcalloc((size_t)wargc, sizeof(char *));
    for (i = 0; i < wargc; i++) {
        args[i] = wide_to_utf8(wargs[i]);
        if (!args[i]) args[i] = xstrdup("");
    }
    LocalFree(wargs);
    if (wargc < 2) {
        print_usage(stdout);
        rc = 2;
    } else if (strcmp(args[1], "--help") == 0 || strcmp(args[1], "-h") == 0) {
        print_usage(stdout);
        rc = 0;
    } else if (strcmp(args[1], "keygen") == 0) {
        rc = cmd_keygen(wargc - 2, args + 2);
    } else if (strcmp(args[1], "admin-token") == 0) {
        rc = cmd_admin_token(wargc - 2, args + 2);
    } else if (strcmp(args[1], "serve") == 0) {
        rc = cmd_serve(wargc - 2, args + 2);
    } else {
        char msg[256];
        snprintf(msg, sizeof(msg), "unknown command: %s", args[1]);
        print_error(msg);
        rc = 2;
    }
    for (i = 0; i < wargc; i++) free(args[i]);
    free(args);
    return rc;
}
