#define _WIN32_WINNT 0x0601
#include <winsock2.h>
#include <ws2tcpip.h>
#include "util.h"
#include "crypto.h"
#include "json.h"
#include "accounts.h"
#include "sharing.h"
#include "server_api.h"

#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <shellapi.h>

extern int sqlite3_initialize(void);

/* --- contract messages (Chinese, identical to backend/sharing.py & accounts.py) --- */
static const char MSG_DENIED[] = "拒绝访问。";
static const char MSG_TOO_LARGE[] = "请求大小无效。";
static const char MSG_LOGIN_REQUIRED[] = "请先登录。";
static const char MSG_LOGIN[] = "请先登录。";
static const char MSG_FORBIDDEN[] = "当前账户没有执行此操作的权限。";
static const char MSG_NOT_FOUND[] = "资源不存在或已撤回。";
static const char MSG_INVALID[] = "请检查资源信息或文件格式。";
static const char MSG_CONFLICT[] = "资源已变化，请刷新后重试。";
static const char MSG_UPLOAD_INCOMPLETE[] = "上传尚未完成，请重新开始。";
static const char MSG_HASH[] = "文件校验未通过，请重新上传。";
static const char MSG_RATE[] = "请求频繁，请稍后再试。";
static const char MSG_STORAGE[] = "共享文件暂时不可用，请稍后重试。";
static const char MSG_DPAPI_FAIL[] = "密码解密失败，请重新输入。";
static const char MSG_PASSWORD_RULE[] = "密码长度需为 1–128 位，且不含控制字符。";
static const char MSG_ACCOUNT_UNAVAILABLE[] = "账户数据不可用，请检查本地账户数据库。";
static const char MSG_BAD_CREDENTIALS[] = "账号或密码不正确。";
static const char MSG_TOO_MANY_ATTEMPTS[] = "登录尝试过多，请稍后再试。";

#define MAX_FILE_BYTES 20971520ULL
#define PART_SIZE 192000ULL
#define MAX_JSON_BYTES 200000ULL
#define MAX_CURSOR_LENGTH 512

struct ServerCtx {
    char *session;
    size_t session_len;
    Auth *auth;
    SharingService *service;
    /* external mode: identity comes from an injected verifier (for example a
       license token issued by the FinEdu authority service); local account
       sessions and /auth routes are not available in this mode. */
    int external;
    SharingIdentityFn verify;
    void *verify_ctx;
};

typedef struct {
    SOCKET sock;
    ServerCtx *ctx;
} ConnThreadArgs;

/* ---------- HTTP plumbing ---------- */
typedef struct {
    char *name;
    char *value;
    size_t value_len;
} Header;

typedef struct {
    char *method;
    char *target;
    char *version;
    char *path;
    char *query;
    Header *headers;
    size_t n_headers;
    size_t cap_headers;
    unsigned char *body;
    size_t body_len;
} Request;

#define CONN_BUF 16384
typedef struct {
    SOCKET sock;
    unsigned char buf[CONN_BUF];
    size_t start;
    size_t end;
} Conn;

static int conn_get_byte(Conn *c, unsigned char *out) {
    if (c->start >= c->end) {
        int n = recv(c->sock, (char *)c->buf, CONN_BUF, 0);
        if (n <= 0) return 0;
        c->start = 0;
        c->end = (size_t)n;
    }
    *out = c->buf[c->start++];
    return 1;
}
static int conn_read_line(Conn *c, StrBuf *line) {
    sb_clear(line);
    for (;;) {
        unsigned char ch;
        if (!conn_get_byte(c, &ch)) return 0;
        if (ch == '\n') break;
        if (ch == '\r') continue;
        sb_append_char(line, (char)ch);
        if (line->len > 32768) return 0;
    }
    sb_reserve(line, 0);
    line->data[line->len] = 0;
    return 1;
}
static int conn_read_exact(Conn *c, unsigned char *dst, size_t n) {
    size_t got = 0;
    while (got < n) {
        if (c->start < c->end) {
            size_t take = c->end - c->start;
            if (take > n - got) take = n - got;
            memcpy(dst + got, c->buf + c->start, take);
            c->start += take;
            got += take;
            continue;
        }
        size_t want = n - got;
        int chunk = (int)(want > 0x40000000U ? 0x40000000U : want);
        int r = recv(c->sock, (char *)(dst + got), chunk, 0);
        if (r <= 0) return 0;
        got += (size_t)r;
    }
    return 1;
}
static int conn_discard(Conn *c, size_t n) {
    unsigned char tmp[8192];
    size_t left = n;
    while (left > 0) {
        size_t take = left > sizeof(tmp) ? sizeof(tmp) : left;
        if (!conn_read_exact(c, tmp, take)) return 0;
        left -= take;
    }
    return 1;
}
static int sock_send_all(SOCKET s, const void *data, size_t len) {
    const char *p = (const char *)data;
    size_t sent = 0;
    while (sent < len) {
        size_t left = len - sent;
        int chunk = (int)(left > 0x40000000U ? 0x40000000U : left);
        int r = send(s, p + sent, chunk, 0);
        if (r <= 0) return 0;
        sent += (size_t)r;
    }
    return 1;
}
static void send_response_raw(Conn *c, int status, const char *reason, const char *content_type,
                              const void *body, size_t len) {
    char head[512];
    int n;
    if (status == 204) {
        n = snprintf(head, sizeof(head), "HTTP/1.1 204 No Content\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n");
    } else if (content_type) {
        n = snprintf(head, sizeof(head),
                     "HTTP/1.1 %d %s\r\nContent-Type: %s\r\nCache-Control: no-store\r\nContent-Length: %llu\r\nConnection: close\r\n\r\n",
                     status, reason, content_type, (unsigned long long)len);
    } else {
        n = snprintf(head, sizeof(head),
                     "HTTP/1.1 %d %s\r\nCache-Control: no-store\r\nContent-Length: %llu\r\nConnection: close\r\n\r\n",
                     status, reason, (unsigned long long)len);
    }
    if (n <= 0) return;
    if (!sock_send_all(c->sock, head, (size_t)n)) return;
    if (len > 0 && body) sock_send_all(c->sock, body, len);
}
static const char *reason_for(int status) {
    switch (status) {
        case 200: return "OK";
        case 201: return "Created";
        case 204: return "No Content";
        case 400: return "Bad Request";
        case 401: return "Unauthorized";
        case 403: return "Forbidden";
        case 404: return "Not Found";
        case 405: return "Method Not Allowed";
        case 409: return "Conflict";
        case 413: return "Payload Too Large";
        case 422: return "Unprocessable Entity";
        case 429: return "Too Many Requests";
        case 503: return "Service Unavailable";
        default: return "Error";
    }
}
static void send_detail(Conn *c, int status, const char *detail) {
    StrBuf body;
    sb_init(&body);
    sb_append_cstr(&body, "{\"detail\":");
    sb_append_json_string(&body, detail, strlen(detail));
    sb_append_char(&body, '}');
    send_response_raw(c, status, reason_for(status), "application/json", body.data, body.len);
    sb_free(&body);
}
static void send_json_buf(Conn *c, int status, StrBuf *body) {
    send_response_raw(c, status, reason_for(status), "application/json", body->data, body->len);
}

static const char *header_get_raw(const Request *req, const char *name, size_t *len_out) {
    for (size_t i = 0; i < req->n_headers; i++) {
        if (_stricmp(req->headers[i].name, name) == 0) {
            if (len_out) *len_out = req->headers[i].value_len;
            return req->headers[i].value;
        }
    }
    if (len_out) *len_out = 0;
    return NULL;
}
static int header_has(const Request *req, const char *name) {
    for (size_t i = 0; i < req->n_headers; i++) {
        if (_stricmp(req->headers[i].name, name) == 0) return 1;
    }
    return 0;
}
static int hexval(int c) {
    if (c >= '0' && c <= '9') return c - '0';
    if (c >= 'a' && c <= 'f') return c - 'a' + 10;
    if (c >= 'A' && c <= 'F') return c - 'A' + 10;
    return -1;
}
static void percent_decode(const char *raw, size_t len, int plus_space, char **out, size_t *out_len) {
    StrBuf bytes;
    sb_init(&bytes);
    for (size_t i = 0; i < len; i++) {
        char ch = raw[i];
        if (plus_space && ch == '+') { sb_append_char(&bytes, ' '); continue; }
        if (ch == '%' && i + 2 < len) {
            int h1 = hexval((unsigned char)raw[i + 1]);
            int h2 = hexval((unsigned char)raw[i + 2]);
            if (h1 >= 0 && h2 >= 0) {
                sb_append_char(&bytes, (char)(h1 * 16 + h2));
                i += 2;
                continue;
            }
        }
        sb_append_char(&bytes, ch);
    }
    size_t rlen = 0;
    char *san = utf8_sanitize((const unsigned char *)(bytes.data ? bytes.data : ""), bytes.len, &rlen);
    sb_free(&bytes);
    *out = san;
    *out_len = rlen;
}
static void query_get(const char *query, const char *key, char **out_val, size_t *out_len, int *present) {
    *present = 0;
    *out_val = xstrdup("");
    *out_len = 0;
    if (!query || !*query) return;
    const char *p = query;
    while (*p) {
        const char *amp = strchr(p, '&');
        size_t pair_len = amp ? (size_t)(amp - p) : strlen(p);
        const char *eq = memchr(p, '=', pair_len);
        size_t kraw_len = eq ? (size_t)(eq - p) : pair_len;
        const char *vraw = eq ? eq + 1 : p + pair_len;
        size_t vraw_len = eq ? pair_len - kraw_len - 1 : 0;
        char *kdec = NULL;
        size_t klen = 0;
        percent_decode(p, kraw_len, 1, &kdec, &klen);
        if (strlen(kdec) == klen && strcmp(kdec, key) == 0) {
            char *vdec = NULL;
            size_t vlen = 0;
            percent_decode(vraw, vraw_len, 1, &vdec, &vlen);
            free(*out_val);
            *out_val = vdec;
            *out_len = vlen;
            *present = 1;
        }
        free(kdec);
        if (!amp) break;
        p = amp + 1;
    }
}
static int media_type_is(const Request *req, const char *expected) {
    size_t len = 0;
    const char *ct = header_get_raw(req, "content-type", &len);
    if (!ct) return 0;
    size_t base_len = len;
    for (size_t i = 0; i < len; i++) {
        if (ct[i] == ';') { base_len = i; break; }
    }
    size_t s = 0, e = base_len;
    while (s < e && (ct[s] == ' ' || ct[s] == '\t')) s++;
    while (e > s && (ct[e - 1] == ' ' || ct[e - 1] == '\t')) e--;
    size_t n = e - s;
    size_t elen = strlen(expected);
    if (n != elen) return 0;
    for (size_t i = 0; i < n; i++) {
        char ch = ct[s + i];
        if (ch >= 'A' && ch <= 'Z') ch = (char)(ch + 32);
        if (ch != expected[i]) return 0;
    }
    return 1;
}
static void free_request(Request *req) {
    free(req->method); free(req->target); free(req->version);
    free(req->path); free(req->query);
    for (size_t i = 0; i < req->n_headers; i++) {
        free(req->headers[i].name);
        free(req->headers[i].value);
    }
    free(req->headers);
    free(req->body);
    memset(req, 0, sizeof(*req));
}
static int read_or_discard_body(Conn *c, Request *req) {
    size_t cl_len = 0;
    const char *cl = header_get_raw(req, "content-length", &cl_len);
    if (!cl || cl_len == 0 || cl_len > 10) return 1;
    uint64_t val = 0;
    for (size_t i = 0; i < cl_len; i++) {
        if (cl[i] < '0' || cl[i] > '9') return 1;
        val = val * 10 + (uint64_t)(cl[i] - '0');
        if (val > 64ULL * 1024ULL * 1024ULL) return 1;
    }
    if (header_has(req, "transfer-encoding")) return 1;
    if (val <= 262144ULL) {
        req->body = xmalloc((size_t)val + 1);
        if (!conn_read_exact(c, req->body, (size_t)val)) return 0;
        req->body[val] = 0;
        req->body_len = (size_t)val;
    } else {
        if (!conn_discard(c, (size_t)val)) return 0;
        req->body_len = (size_t)val;
    }
    return 1;
}
static int parse_http_request(Conn *c, Request *req) {
    memset(req, 0, sizeof(*req));
    StrBuf line;
    sb_init(&line);
    if (!conn_read_line(c, &line) || line.len == 0) { sb_free(&line); return 0; }
    char *sp1 = strchr(line.data, ' ');
    if (!sp1) { sb_free(&line); return 0; }
    *sp1 = 0;
    char *sp2 = strchr(sp1 + 1, ' ');
    if (!sp2) { sb_free(&line); return 0; }
    *sp2 = 0;
    req->method = xstrdup(line.data);
    req->target = xstrdup(sp1 + 1);
    req->version = xstrdup(sp2 + 1);
    int ok = 1;
    for (;;) {
        if (!conn_read_line(c, &line)) { ok = 0; break; }
        if (line.len == 0) break;
        char *colon = strchr(line.data, ':');
        if (!colon) { ok = 0; break; }
        *colon = 0;
        const char *vn = colon + 1;
        size_t vlen = line.len - (size_t)(vn - line.data);
        while (vlen > 0 && (*vn == ' ' || *vn == '\t')) { vn++; vlen--; }
        while (vlen > 0 && (vn[vlen - 1] == ' ' || vn[vlen - 1] == '\t')) vlen--;
        if (req->n_headers == req->cap_headers) {
            req->cap_headers = req->cap_headers ? req->cap_headers * 2 : 16;
            req->headers = xrealloc(req->headers, req->cap_headers * sizeof(Header));
        }
        Header *h = &req->headers[req->n_headers++];
        h->name = xstrdup(line.data);
        h->value = xstrndup(vn, vlen);
        h->value_len = vlen;
        if (req->n_headers > 256) { ok = 0; break; }
    }
    if (!ok) { sb_free(&line); return 0; }
    /* split target into path and query */
    char *qm = strchr(req->target, '?');
    if (qm) {
        *qm = 0;
        req->query = xstrdup(qm + 1);
    } else {
        req->query = xstrdup("");
    }
    size_t plen = 0;
    percent_decode(req->target, strlen(req->target), 0, &req->path, &plen);
    sb_free(&line);
    if (!read_or_discard_body(c, req)) return 0;
    return 1;
}

/* ---------- JSON helpers local to request validation ---------- */
static int json_str_eq_lit_local(const JsonValue *v, const char *lit) {
    if (!v || v->type != JSON_STRING) return 0;
    size_t n = strlen(lit);
    return v->slen == n && memcmp(v->str, lit, n) == 0;
}
static int json_is_nonneg_int_local(const JsonValue *v) {
    if (!v || v->type != JSON_INT || !v->fits) return 0;
    if (v->neg && v->mag != 0) return 0;
    return 1;
}
typedef struct {
    char *kind;
    char *title;
    size_t title_len;
    char *description;
    size_t description_len;
    char *file_name;
    uint64_t size;
    char *sha256;
} Meta;
static void meta_free(Meta *m) {
    free(m->kind); free(m->title); free(m->description); free(m->file_name); free(m->sha256);
    memset(m, 0, sizeof(*m));
}
static int validate_upload_metadata(const char *raw, size_t len, Meta *m) {
    memset(m, 0, sizeof(*m));
    JsonValue *root = json_parse(raw, len);
    if (!root) return 0;
    static const char *keys[] = { "kind", "title", "description", "fileName", "size", "sha256" };
    int ok = 0;
    if (json_object_has_exact_keys(root, keys, 6)) {
        const JsonValue *kind = json_object_get(root, "kind");
        const JsonValue *title = json_object_get(root, "title");
        const JsonValue *desc = json_object_get(root, "description");
        const JsonValue *fname = json_object_get(root, "fileName");
        const JsonValue *size = json_object_get(root, "size");
        const JsonValue *sha = json_object_get(root, "sha256");
        const char *kind_lit = NULL;
        if (json_str_eq_lit_local(kind, "document")) kind_lit = "document";
        else if (json_str_eq_lit_local(kind, "skill")) kind_lit = "skill";
        if (kind_lit && title && title->type == JSON_STRING && desc && desc->type == JSON_STRING &&
            fname && fname->type == JSON_STRING && sha && sha->type == JSON_STRING) {
            size_t st = 0, en = 0;
            py_strip_range(title->str, title->slen, &st, &en);
            size_t tlen = en - st;
            size_t tunits = utf8_units_n(title->str + st, tlen);
            size_t dunits = utf8_units_n(desc->str, desc->slen);
            int good = tunits >= 1 && tunits <= 80 && dunits <= 500;
            if (good) good = valid_file_name_n(fname->str, fname->slen) && kind_extension_ok_n(kind_lit, fname->str, fname->slen);
            if (good) good = json_is_nonneg_int_local(size) && size->mag >= 1 && size->mag <= MAX_FILE_BYTES;
            if (good) good = sha->slen == 64 && is_sha256_hex_n(sha->str, 64, 0);
            if (good) {
                m->kind = xstrdup(kind_lit);
                m->title = xstrndup(title->str + st, tlen);
                m->title_len = tlen;
                m->description = xstrndup(desc->str, desc->slen);
                m->description_len = desc->slen;
                m->file_name = xstrndup(fname->str, fname->slen);
                m->size = (uint64_t)size->mag;
                m->sha256 = xmalloc(65);
                ascii_lower_copy(sha->str, 64, m->sha256);
                ok = 1;
            }
        }
    }
    json_free(root);
    if (!ok) meta_free(m);
    return ok;
}
static int parse_password_utf16le(const unsigned char *bytes, size_t len, char **out_utf8, size_t *out_len) {
    if (len % 2 != 0) return 0;
    StrBuf sb;
    sb_init(&sb);
    size_t n = len / 2;
    size_t count = 0;
    for (size_t i = 0; i < n; i++) {
        uint32_t u = (uint32_t)bytes[i * 2] | ((uint32_t)bytes[i * 2 + 1] << 8);
        uint32_t cp;
        if (u >= 0xD800 && u <= 0xDBFF) {
            if (i + 1 >= n) { sb_free(&sb); return 0; }
            uint32_t u2 = (uint32_t)bytes[(i + 1) * 2] | ((uint32_t)bytes[(i + 1) * 2 + 1] << 8);
            if (u2 < 0xDC00 || u2 > 0xDFFF) { sb_free(&sb); return 0; }
            cp = 0x10000 + ((u - 0xD800) << 10) + (u2 - 0xDC00);
            i++;
        } else if (u >= 0xDC00 && u <= 0xDFFF) {
            sb_free(&sb);
            return 0;
        } else {
            cp = u;
        }
        if (cp < 32 || cp == 127) { sb_free(&sb); return 0; }
        count++;
        sb_append_cp(&sb, cp);
    }
    if (count < 1 || count > 128) { sb_free(&sb); return 0; }
    sb_reserve(&sb, 0);
    sb.data[sb.len] = 0;
    *out_len = sb.len;
    *out_utf8 = sb_detach(&sb);
    return 1;
}
static void gen_prefixed_id(char *out, size_t out_sz, const char *prefix) {
    unsigned char rnd[12];
    random_bytes(rnd, sizeof(rnd));
    char hex[25];
    hex_lower(rnd, sizeof(rnd), hex);
    snprintf(out, out_sz, "%s%s", prefix, hex);
}
/* Returns the request credential: X-FinEdu-Auth in legacy mode, or the token
   from "Authorization: Bearer <token>" in external mode. */
static const char *credential_value(ServerCtx *ctx, const Request *req, size_t *out_len) {
    *out_len = 0;
    if (!ctx->external) return header_get_raw(req, "x-finedu-auth", out_len);
    size_t vlen = 0;
    const char *v = header_get_raw(req, "authorization", &vlen);
    if (!v || vlen < 8) return NULL;
    if ((v[0] | 0x20) != 'b' || (v[1] | 0x20) != 'e' || (v[2] | 0x20) != 'a' ||
        (v[3] | 0x20) != 'r' || (v[4] | 0x20) != 'e' || (v[5] | 0x20) != 'r') {
        return NULL;
    }
    size_t i = 6;
    if (i >= vlen || (v[i] != ' ' && v[i] != '\t')) return NULL;
    while (i < vlen && (v[i] == ' ' || v[i] == '\t')) i++;
    if (i >= vlen) return NULL;
    *out_len = vlen - i;
    return v + i;
}
static int get_identity(ServerCtx *ctx, const Request *req, char **out_user, const char **out_role,
                        char **out_space) {
    size_t blen = 0;
    const char *bearer = credential_value(ctx, req, &blen);
    if (ctx->external) {
        if (!ctx->verify || !bearer || blen == 0) return 0;
        char *user = NULL;
        const char *role = NULL;
        char *space = NULL;
        if (!ctx->verify(ctx->verify_ctx, bearer, blen, &user, &role, &space) || !user || !role) {
            free(user);
            free(space);
            return 0;
        }
        *out_user = user;
        *out_role = role;
        *out_space = space ? space : xstrdup("local");
        return 1;
    }
    char *user = auth_username_for_token(ctx->auth, bearer ? bearer : "", bearer ? blen : 0);
    if (!user) return 0;
    const char *role = role_for_username_n(user, strlen(user));
    if (!role) { free(user); return 0; }
    *out_user = user;
    *out_role = role;
    *out_space = xstrdup("local");
    return 1;
}

/* ---------- auth handlers ---------- */
static void handle_auth_state(ServerCtx *ctx, Conn *c, const Request *req) {
    size_t blen = 0;
    const char *bearer = credential_value(ctx, req, &blen);
    StrBuf out;
    sb_init(&out);
    auth_state_json(ctx->auth, bearer ? bearer : "", bearer ? blen : 0, &out);
    send_json_buf(c, 200, &out);
    sb_free(&out);
}
static void handle_login(ServerCtx *ctx, Conn *c, const Request *req) {
    char *username = NULL;
    size_t ulen = 0;
    int present = 0;
    query_get(req->query, "username", &username, &ulen, &present);
    unsigned char *plain = NULL;
    size_t plen = 0;
    if (!dpapi_unprotect(req->body ? req->body : (const unsigned char *)"", req->body_len, &plain, &plen)) {
        free(username);
        send_detail(c, 400, MSG_DPAPI_FAIL);
        return;
    }
    char *pwd = NULL;
    size_t pwd_len = 0;
    int ok = parse_password_utf16le(plain, plen, &pwd, &pwd_len);
    if (plain) {
        if (plen > 0) SecureZeroMemory(plain, plen);
        free(plain);
    }
    if (!ok) {
        free(username);
        send_detail(c, 400, MSG_PASSWORD_RULE);
        return;
    }
    char *token = NULL;
    unsigned char salt[16];
    memset(salt, 0, sizeof(salt));
    int res = auth_login(ctx->auth, username, ulen, (const unsigned char *)pwd, pwd_len, &token, salt);
    if (pwd) {
        if (pwd_len > 0) SecureZeroMemory(pwd, pwd_len);
        free(pwd);
    }
    if (res == LOGIN_OK) {
        int demo = (ulen == 7 && memcmp(username, "teacher", 7) == 0) ||
                   (ulen == 7 && memcmp(username, "student", 7) == 0);
        char profile[33] = { 0 };
        if (!demo) {
            unsigned char h[32];
            char hex[65];
            sha256_buf(salt, sizeof(salt), h);
            hex_lower(h, 32, hex);
            memcpy(profile, hex, 32);
            profile[32] = 0;
        }
        StrBuf out;
        sb_init(&out);
        sb_append_cstr(&out, "{\"token\":");
        sb_append_json_string(&out, token, strlen(token));
        sb_append_cstr(&out, ",\"username\":");
        sb_append_json_string(&out, username, ulen);
        if (demo) {
            sb_append_cstr(&out, ",\"profile\":null}");
        } else {
            sb_append_cstr(&out, ",\"profile\":");
            sb_append_json_string(&out, profile, 32);
            sb_append_char(&out, '}');
        }
        send_json_buf(c, 200, &out);
        sb_free(&out);
        free(token);
    } else if (res == LOGIN_INVALID) {
        send_detail(c, 401, MSG_BAD_CREDENTIALS);
    } else if (res == LOGIN_LOCKED) {
        send_detail(c, 429, MSG_TOO_MANY_ATTEMPTS);
    } else {
        send_detail(c, 503, MSG_ACCOUNT_UNAVAILABLE);
    }
    free(username);
}
static void handle_logout(ServerCtx *ctx, Conn *c, const Request *req) {
    size_t blen = 0;
    const char *bearer = credential_value(ctx, req, &blen);
    const char *tok = bearer ? bearer : "";
    sharing_revoke_session(ctx->service, tok, blen);
    auth_logout_token(ctx->auth, tok, blen);
    StrBuf out;
    sb_init(&out);
    sb_append_cstr(&out, "{\"authenticated\":false}");
    send_json_buf(c, 200, &out);
    sb_free(&out);
}

/* ---------- sharing handlers ---------- */
static void handle_list(ServerCtx *ctx, Conn *c, const Request *req) {
    char *user = NULL;
    const char *role = NULL;
    char *space = NULL;
    if (!get_identity(ctx, req, &user, &role, &space)) {
        send_detail(c, 401, MSG_LOGIN);
        return;
    }
    if (!sharing_ready(ctx->service)) {
        free(user); free(space);
        send_detail(c, 503, MSG_STORAGE);
        return;
    }
    char *q = NULL;
    size_t q_len = 0;
    int q_present = 0;
    query_get(req->query, "q", &q, &q_len, &q_present);
    if (utf8_units_n(q, q_len) > 80) {
        free(q); free(user); free(space);
        send_detail(c, 422, MSG_INVALID);
        return;
    }
    char *raw_kind = NULL;
    size_t kind_len = 0;
    int kind_present = 0;
    query_get(req->query, "kind", &raw_kind, &kind_len, &kind_present);
    const char *kind = NULL;
    if (kind_present && kind_len > 0) {
        if (kind_len == 8 && memcmp(raw_kind, "document", 8) == 0) kind = "document";
        else if (kind_len == 5 && memcmp(raw_kind, "skill", 5) == 0) kind = "skill";
        else {
            free(raw_kind); free(q); free(user); free(space);
            send_detail(c, 422, MSG_INVALID);
            return;
        }
    }
    char *raw_mine = NULL;
    size_t mine_len = 0;
    int mine_present = 0;
    query_get(req->query, "mine", &raw_mine, &mine_len, &mine_present);
    int mine = 0;
    if (mine_present) {
        if (mine_len == 4 && memcmp(raw_mine, "true", 4) == 0) mine = 1;
        else if (mine_len == 5 && memcmp(raw_mine, "false", 5) == 0) mine = 0;
        else {
            free(raw_mine); free(raw_kind); free(q); free(user); free(space);
            send_detail(c, 422, MSG_INVALID);
            return;
        }
    }
    char *raw_limit = NULL;
    size_t limit_len = 0;
    int limit_present = 0;
    query_get(req->query, "limit", &raw_limit, &limit_len, &limit_present);
    int limit = 20;
    if (limit_present) {
        int good = limit_len >= 1 && limit_len <= 3;
        for (size_t i = 0; good && i < limit_len; i++) {
            if (raw_limit[i] < '0' || raw_limit[i] > '9') good = 0;
        }
        if (good) {
            int v = 0;
            for (size_t i = 0; i < limit_len; i++) v = v * 10 + (raw_limit[i] - '0');
            if (v < 1 || v > 100) good = 0;
            limit = v;
        }
        if (!good) {
            free(raw_limit); free(raw_mine); free(raw_kind); free(q); free(user); free(space);
            send_detail(c, 422, MSG_INVALID);
            return;
        }
    }
    char *cursor = NULL;
    size_t cursor_len = 0;
    int cursor_present = 0;
    query_get(req->query, "cursor", &cursor, &cursor_len, &cursor_present);
    StrBuf body;
    sb_init(&body);
    int status = 0;
    sharing_list(ctx->service, user, space, kind, q, q_len, mine, limit, cursor, cursor_len, &body, &status);
    if (status == 200) send_json_buf(c, 200, &body);
    else if (status == 422) send_detail(c, 422, MSG_INVALID);
    else send_detail(c, 503, MSG_STORAGE);
    sb_free(&body);
    free(cursor); free(raw_limit); free(raw_mine); free(raw_kind); free(q); free(user); free(space);
}
static void handle_create_upload(ServerCtx *ctx, Conn *c, const Request *req) {
    char *user = NULL;
    const char *role = NULL;
    char *space = NULL;
    if (!get_identity(ctx, req, &user, &role, &space)) {
        send_detail(c, 401, MSG_LOGIN);
        return;
    }
    SharingService *svc = ctx->service;
    if (!sharing_ready(svc)) {
        free(user); free(space);
        send_detail(c, 503, MSG_STORAGE);
        return;
    }
    if (!media_type_is(req, "application/json")) {
        free(user); free(space);
        send_detail(c, 422, MSG_INVALID);
        return;
    }
    if (req->body_len > MAX_JSON_BYTES) {
        free(user); free(space);
        send_detail(c, 413, MSG_TOO_LARGE);
        return;
    }
    Meta meta;
    const char *raw = req->body ? (const char *)req->body : "";
    if (!validate_upload_metadata(raw, req->body_len, &meta)) {
        free(user); free(space);
        send_detail(c, 422, MSG_INVALID);
        return;
    }
    size_t blen = 0;
    const char *bearer = credential_value(ctx, req, &blen);
    char digest[65];
    if (!sharing_session_digest(bearer ? bearer : "", blen, digest)) {
        meta_free(&meta);
        free(user); free(space);
        send_detail(c, 500, "Internal Server Error");
        return;
    }
    int status = 0;
    const char *err = NULL;
    char upload_id[40] = { 0 };
    EnterCriticalSection(&svc->lock);
    if (!sharing_live_locked(svc)) {
        status = 503; err = MSG_STORAGE;
    } else {
        sharing_cleanup_locked(svc, monotonic_seconds());
        if (sharing_pending_quota_exceeded_locked(svc, user, space, meta.size)) {
            status = 429; err = MSG_RATE;
        } else if (sharing_disk_space_low_locked(svc, meta.size)) {
            status = 503; err = MSG_STORAGE;
        } else {
            gen_prefixed_id(upload_id, sizeof(upload_id), "up_");
            if (!sharing_prepare_upload_locked(svc, upload_id)) {
                status = 503; err = MSG_STORAGE;
            } else {
                sharing_add_ticket_locked(svc, upload_id, user, role, space, digest, meta.kind,
                                          meta.title, meta.title_len, meta.description, meta.description_len,
                                          meta.file_name, meta.size, meta.sha256);
                status = 201;
            }
        }
    }
    LeaveCriticalSection(&svc->lock);
    if (status == 201) {
        StrBuf out;
        sb_init(&out);
        sb_append_cstr(&out, "{\"uploadId\":");
        sb_append_json_string(&out, upload_id, strlen(upload_id));
        sb_append_char(&out, '}');
        send_json_buf(c, 201, &out);
        sb_free(&out);
    } else {
        send_detail(c, status, err);
    }
    meta_free(&meta);
    free(user); free(space);
}
static int parse_part_index(const char *s, int *out_index) {
    size_t len = strlen(s);
    if (len < 1 || len > 6) return 0;
    if (s[0] == '0') {
        if (len != 1) return 0;
        *out_index = 0;
        return 1;
    }
    if (s[0] < '1' || s[0] > '9') return 0;
    int v = 0;
    for (size_t i = 0; i < len; i++) {
        if (s[i] < '0' || s[i] > '9') return 0;
        v = v * 10 + (s[i] - '0');
    }
    *out_index = v;
    return 1;
}
static void handle_upload_part(ServerCtx *ctx, Conn *c, const Request *req, const char *upload_id, const char *index_str) {
    char *user = NULL;
    const char *role = NULL;
    char *space = NULL;
    if (!get_identity(ctx, req, &user, &role, &space)) {
        send_detail(c, 401, MSG_LOGIN);
        return;
    }
    SharingService *svc = ctx->service;
    if (!sharing_ready(svc)) {
        free(user); free(space);
        send_detail(c, 503, MSG_STORAGE);
        return;
    }
    if (!id_pattern_ok_n(upload_id, strlen(upload_id))) {
        free(user); free(space);
        send_detail(c, 404, MSG_NOT_FOUND);
        return;
    }
    int index = 0;
    if (!parse_part_index(index_str, &index)) {
        free(user); free(space);
        send_detail(c, 422, MSG_INVALID);
        return;
    }
    if (!media_type_is(req, "application/octet-stream")) {
        free(user); free(space);
        send_detail(c, 422, MSG_INVALID);
        return;
    }
    if (req->body_len > PART_SIZE) {
        free(user); free(space);
        send_detail(c, 413, MSG_TOO_LARGE);
        return;
    }
    size_t blen = 0;
    const char *bearer = credential_value(ctx, req, &blen);
    char digest[65];
    if (!sharing_session_digest(bearer ? bearer : "", blen, digest)) {
        free(user); free(space);
        send_detail(c, 500, "Internal Server Error");
        return;
    }
    int status = 204;
    const char *err = NULL;
    int send_204 = 0;
    EnterCriticalSection(&svc->lock);
    if (!sharing_live_locked(svc)) {
        status = 503; err = MSG_STORAGE;
    } else {
        sharing_cleanup_locked(svc, monotonic_seconds());
        UploadTicket *t = sharing_find_ticket_locked(svc, upload_id);
        if (!t || strcmp(t->space, space) != 0 || strcmp(t->owner, user) != 0 ||
            !ct_equal_bytes(t->token_digest, 64, digest, 64)) {
            status = 404; err = MSG_NOT_FOUND;
        } else if (t->state != TICKET_OPEN) {
            status = 409; err = MSG_CONFLICT;
        } else if (index < t->part_count) {
            unsigned char *existing = NULL;
            size_t elen = 0;
            int rr = sharing_read_part_locked(svc, upload_id, index, &existing, &elen);
            if (rr != SH_OK) {
                status = 503; err = MSG_STORAGE;
            } else if (elen == req->body_len && (elen == 0 || memcmp(existing, req->body, elen) == 0)) {
                status = 204; send_204 = 1;
            } else {
                status = 409; err = MSG_CONFLICT;
            }
            free(existing);
        } else if ((uint64_t)index > (uint64_t)t->part_count) {
            status = 409; err = MSG_CONFLICT;
        } else if (t->received >= t->size) {
            status = 409; err = MSG_CONFLICT;
        } else {
            uint64_t remaining = t->size - t->received;
            uint64_t expected = remaining < PART_SIZE ? remaining : PART_SIZE;
            if ((uint64_t)req->body_len != expected) {
                status = 422; err = MSG_INVALID;
            } else if (!sharing_write_part_locked(svc, upload_id, index, req->body, req->body_len)) {
                status = 503; err = MSG_STORAGE;
            } else {
                t->part_count++;
                t->received += req->body_len;
                status = 204; send_204 = 1;
            }
        }
    }
    LeaveCriticalSection(&svc->lock);
    if (send_204) send_response_raw(c, 204, "No Content", NULL, NULL, 0);
    else if (err) send_detail(c, status, err);
    free(user); free(space);
}
static void handle_complete(ServerCtx *ctx, Conn *c, const Request *req, const char *upload_id) {
    char *user = NULL;
    const char *role = NULL;
    char *space = NULL;
    if (!get_identity(ctx, req, &user, &role, &space)) {
        send_detail(c, 401, MSG_LOGIN);
        return;
    }
    SharingService *svc = ctx->service;
    if (!sharing_ready(svc)) {
        free(user); free(space);
        send_detail(c, 503, MSG_STORAGE);
        return;
    }
    if (!id_pattern_ok_n(upload_id, strlen(upload_id))) {
        free(user); free(space);
        send_detail(c, 404, MSG_NOT_FOUND);
        return;
    }
    if (req->body_len != 0) {
        free(user); free(space);
        send_detail(c, 422, MSG_INVALID);
        return;
    }
    size_t blen = 0;
    const char *bearer = credential_value(ctx, req, &blen);
    char digest[65];
    if (!sharing_session_digest(bearer ? bearer : "", blen, digest)) {
        free(user); free(space);
        send_detail(c, 500, "Internal Server Error");
        return;
    }
    int status = 204;
    const char *err = NULL;
    int send_204 = 0;
    EnterCriticalSection(&svc->lock);
    if (!sharing_live_locked(svc)) {
        status = 503; err = MSG_STORAGE;
    } else {
        sharing_cleanup_locked(svc, monotonic_seconds());
        UploadTicket *t = sharing_find_ticket_locked(svc, upload_id);
        if (!t || strcmp(t->space, space) != 0 || strcmp(t->owner, user) != 0 ||
            !ct_equal_bytes(t->token_digest, 64, digest, 64)) {
            status = 404; err = MSG_NOT_FOUND;
        } else if (t->state == TICKET_COMPLETED) {
            status = 204; send_204 = 1;
        } else if (t->state != TICKET_OPEN) {
            status = 409; err = MSG_CONFLICT;
        } else if (t->received != t->size) {
            status = 409; err = MSG_UPLOAD_INCOMPLETE;
        } else {
            unsigned char *data = NULL;
            size_t data_len = 0;
            int rr = sharing_assemble_parts_locked(svc, t, &data, &data_len);
            if (rr == SH_STORAGE) {
                status = 503; err = MSG_STORAGE;
            } else if (rr == SH_INVALID) {
                sharing_fail_upload_locked(svc, t);
                status = 409; err = MSG_UPLOAD_INCOMPLETE;
            } else if ((uint64_t)data_len != t->size) {
                free(data);
                sharing_fail_upload_locked(svc, t);
                status = 422; err = MSG_INVALID;
            } else {
                unsigned char h[32];
                char hex[65];
                int hash_ok = sha256_buf(data, data_len, h);
                if (hash_ok) {
                    hex_lower(h, 32, hex);
                    if (!ct_equal_bytes(hex, 64, t->sha256, 64)) hash_ok = 0;
                }
                if (!hash_ok) {
                    free(data);
                    sharing_fail_upload_locked(svc, t);
                    status = 422; err = MSG_HASH;
                } else if (!valid_content(t->kind, t->file_name, data, data_len)) {
                    free(data);
                    sharing_fail_upload_locked(svc, t);
                    status = 422; err = MSG_INVALID;
                } else if (sharing_published_quota_exceeded_locked(svc, space, t->size)) {
                    free(data);
                    sharing_fail_upload_locked(svc, t);
                    status = 429; err = MSG_RATE;
                } else if (sharing_disk_space_low_locked(svc, t->size)) {
                    free(data);
                    sharing_fail_upload_locked(svc, t);
                    status = 503; err = MSG_STORAGE;
                } else {
                    char res_id[40];
                    gen_prefixed_id(res_id, sizeof(res_id), "res_");
                    unsigned __int128 created_ns = sharing_next_ns_locked(svc);
                    char created_at[32];
                    int time_ok = format_time_ns(created_ns, created_at) && can_sort_later_ns(created_ns);
                    if (!time_ok) {
                        free(data);
                        status = 503; err = MSG_STORAGE;
                    } else {
                        Resource *res = sharing_make_resource(res_id, t->owner, t->role, t->space, t->kind,
                                                              t->title, t->title_len, t->description, t->description_len,
                                                              t->file_name, t->size, t->sha256, created_ns, created_at);
                        if (!sharing_publish_locked(svc, res, data, data_len)) {
                            sharing_free_resource(res);
                            free(data);
                            status = 503; err = MSG_STORAGE;
                        } else {
                            free(data);
                            sharing_add_resource_locked(svc, res);
                            sharing_mark_completed_locked(svc, t, res_id);
                            status = 204; send_204 = 1;
                        }
                    }
                }
            }
        }
    }
    LeaveCriticalSection(&svc->lock);
    if (send_204) send_response_raw(c, 204, "No Content", NULL, NULL, 0);
    else if (err) send_detail(c, status, err);
    free(user); free(space);
}
static void handle_download(ServerCtx *ctx, Conn *c, const Request *req, const char *resource_id) {
    char *user = NULL;
    const char *role = NULL;
    char *space = NULL;
    if (!get_identity(ctx, req, &user, &role, &space)) {
        send_detail(c, 401, MSG_LOGIN);
        return;
    }
    SharingService *svc = ctx->service;
    if (!sharing_ready(svc)) {
        send_detail(c, 503, MSG_STORAGE);
        return;
    }
    if (!id_pattern_ok_n(resource_id, strlen(resource_id))) {
        send_detail(c, 404, MSG_NOT_FOUND);
        return;
    }
    int status = 200;
    const char *err = NULL;
    unsigned char *data = NULL;
    size_t data_len = 0;
    EnterCriticalSection(&svc->lock);
    if (!sharing_live_locked(svc)) {
        status = 503; err = MSG_STORAGE;
    } else {
        Resource *r = sharing_find_resource_locked(svc, resource_id);
        if (!r || strcmp(r->space, space) != 0) {
            status = 404; err = MSG_NOT_FOUND;
        } else {
            int rr = sharing_read_resource_locked(svc, r, &data, &data_len);
            if (rr == SH_CORRUPT) {
                sharing_forget_resource_locked(svc, r);
                status = 503; err = MSG_STORAGE;
            } else if (rr == SH_STORAGE) {
                status = 503; err = MSG_STORAGE;
            } else {
                status = 200;
            }
        }
    }
    LeaveCriticalSection(&svc->lock);
    if (status == 200 && data) {
        send_response_raw(c, 200, "OK", "application/octet-stream", data, data_len);
    } else if (err) {
        send_detail(c, status, err);
    } else {
        send_detail(c, 503, MSG_STORAGE);
    }
    free(data);
}
static void handle_withdraw(ServerCtx *ctx, Conn *c, const Request *req, const char *resource_id) {
    char *user = NULL;
    const char *role = NULL;
    char *space = NULL;
    if (!get_identity(ctx, req, &user, &role, &space)) {
        send_detail(c, 401, MSG_LOGIN);
        return;
    }
    SharingService *svc = ctx->service;
    if (!sharing_ready(svc)) {
        free(user); free(space);
        send_detail(c, 503, MSG_STORAGE);
        return;
    }
    if (!id_pattern_ok_n(resource_id, strlen(resource_id))) {
        free(user); free(space);
        send_detail(c, 404, MSG_NOT_FOUND);
        return;
    }
    int status = 204;
    const char *err = NULL;
    int send_204 = 0;
    EnterCriticalSection(&svc->lock);
    if (!sharing_live_locked(svc)) {
        status = 503; err = MSG_STORAGE;
    } else {
        Resource *r = sharing_find_resource_locked(svc, resource_id);
        if (!r || strcmp(r->space, space) != 0) {
            status = 404; err = MSG_NOT_FOUND;
        } else if (strcmp(r->owner, user) != 0) {
            status = 403; err = MSG_FORBIDDEN;
        } else if (!sharing_withdraw_locked(svc, resource_id)) {
            status = 503; err = MSG_STORAGE;
        } else {
            status = 204; send_204 = 1;
        }
    }
    LeaveCriticalSection(&svc->lock);
    if (send_204) send_response_raw(c, 204, "No Content", NULL, NULL, 0);
    else if (err) send_detail(c, status, err);
    free(user); free(space);
}

/* ---------- routing & middleware ---------- */
static void send_not_found(Conn *c) { send_detail(c, 404, "Not Found"); }
static void send_method_not_allowed(Conn *c) { send_detail(c, 405, "Method Not Allowed"); }

static void dispatch(ServerCtx *ctx, Conn *c, Request *req) {
    const char *p = req->path;
    const char *m = req->method;
    if (strcmp(p, "/auth/state") == 0) {
        if (strcmp(m, "GET") == 0) handle_auth_state(ctx, c, req);
        else send_method_not_allowed(c);
        return;
    }
    if (strcmp(p, "/auth/login") == 0) {
        if (strcmp(m, "POST") == 0) handle_login(ctx, c, req);
        else send_method_not_allowed(c);
        return;
    }
    if (strcmp(p, "/auth/logout") == 0) {
        if (strcmp(m, "DELETE") == 0) handle_logout(ctx, c, req);
        else send_method_not_allowed(c);
        return;
    }
    if (strcmp(p, "/sharing/v1/resources") == 0) {
        if (strcmp(m, "GET") == 0) handle_list(ctx, c, req);
        else send_method_not_allowed(c);
        return;
    }
    if (strcmp(p, "/sharing/v1/uploads") == 0) {
        if (strcmp(m, "POST") == 0) handle_create_upload(ctx, c, req);
        else send_method_not_allowed(c);
        return;
    }
    const char *uploads_prefix = "/sharing/v1/uploads/";
    size_t uploads_plen = strlen(uploads_prefix);
    if (strncmp(p, uploads_prefix, uploads_plen) == 0) {
        const char *rest = p + uploads_plen;
        const char *slash = strchr(rest, '/');
        if (slash) {
            size_t id_len = (size_t)(slash - rest);
            const char *tail = slash + 1;
            char *upload_id = xstrndup(rest, id_len);
            if (strcmp(tail, "complete") == 0) {
                if (strcmp(m, "POST") == 0) handle_complete(ctx, c, req, upload_id);
                else send_method_not_allowed(c);
                free(upload_id);
                return;
            }
            const char *parts_prefix = "parts/";
            if (strncmp(tail, parts_prefix, strlen(parts_prefix)) == 0) {
                const char *idx = tail + strlen(parts_prefix);
                if (strchr(idx, '/') == NULL) {
                    if (strcmp(m, "POST") == 0) handle_upload_part(ctx, c, req, upload_id, idx);
                    else send_method_not_allowed(c);
                    free(upload_id);
                    return;
                }
            }
            free(upload_id);
        }
        send_not_found(c);
        return;
    }
    const char *resources_prefix = "/sharing/v1/resources/";
    size_t resources_plen = strlen(resources_prefix);
    if (strncmp(p, resources_prefix, resources_plen) == 0) {
        const char *rest = p + resources_plen;
        const char *slash = strchr(rest, '/');
        if (!slash) {
            if (strcmp(m, "DELETE") == 0) handle_withdraw(ctx, c, req, rest);
            else send_method_not_allowed(c);
            return;
        }
        size_t id_len = (size_t)(slash - rest);
        const char *tail = slash + 1;
        if (strcmp(tail, "content") == 0) {
            char *rid = xstrndup(rest, id_len);
            if (strcmp(m, "GET") == 0) handle_download(ctx, c, req, rid);
            else send_method_not_allowed(c);
            free(rid);
            return;
        }
        send_not_found(c);
        return;
    }
    send_not_found(c);
}

static void handle_connection(ServerCtx *ctx, Conn *c) {
    Request req;
    if (!parse_http_request(c, &req)) {
        free_request(&req);
        return;
    }
    /* 1. process session token (legacy only) + reject Origin */
    if (header_has(&req, "origin")) {
        send_detail(c, 403, MSG_DENIED);
        free_request(&req);
        return;
    }
    if (!ctx->external) {
        size_t slen = 0;
        const char *supplied = header_get_raw(&req, "x-finedu-session", &slen);
        const char *supplied_p = supplied ? supplied : "";
        if (!ct_equal_bytes(supplied_p, supplied ? slen : 0, ctx->session, ctx->session_len)) {
            send_detail(c, 403, MSG_DENIED);
            free_request(&req);
            return;
        }
    }
    /* 2. PUT/POST need a valid decimal Content-Length, no Transfer-Encoding */
    if (strcmp(req.method, "PUT") == 0 || strcmp(req.method, "POST") == 0) {
        int bad = 0;
        if (header_has(&req, "transfer-encoding")) {
            bad = 1;
        } else {
            size_t cl_len = 0;
            const char *cl = header_get_raw(&req, "content-length", &cl_len);
            size_t limit = (strcmp(req.method, "PUT") == 0 || strncmp(req.path, "/auth/", 6) == 0) ? 4096 : 200000;
            if (!cl || cl_len == 0 || cl_len > 6) {
                bad = 1;
            } else {
                uint64_t v = 0;
                for (size_t i = 0; i < cl_len; i++) {
                    if (cl[i] < '0' || cl[i] > '9') { bad = 1; break; }
                    v = v * 10 + (uint64_t)(cl[i] - '0');
                }
                if (!bad && v > limit) bad = 1;
            }
        }
        if (bad) {
            send_detail(c, 413, MSG_TOO_LARGE);
            free_request(&req);
            return;
        }
    }
    /* 3. identity required */
    if (ctx->external) {
        if (strncmp(req.path, "/sharing/v1/", 12) != 0) {
            send_detail(c, 404, "Not Found");
            free_request(&req);
            return;
        }
        size_t blen = 0;
        const char *cred = credential_value(ctx, &req, &blen);
        if (!cred || blen == 0) {
            send_detail(c, 401, MSG_LOGIN_REQUIRED);
            free_request(&req);
            return;
        }
    } else {
        int auth_free = strcmp(req.path, "/auth/state") == 0 || strcmp(req.path, "/auth/login") == 0;
        if (!auth_free) {
            size_t blen = 0;
            const char *bearer = header_get_raw(&req, "x-finedu-auth", &blen);
            if (!auth_verify_token(ctx->auth, bearer ? bearer : "", bearer ? blen : 0)) {
                send_detail(c, 401, MSG_LOGIN_REQUIRED);
                free_request(&req);
                return;
            }
        }
    }
    dispatch(ctx, c, &req);
    free_request(&req);
}

static DWORD WINAPI conn_thread(LPVOID param) {
    ConnThreadArgs *args = (ConnThreadArgs *)param;
    Conn *c = xcalloc(1, sizeof(Conn));
    c->sock = args->sock;
    handle_connection(args->ctx, c);
    closesocket(args->sock);
    free(c);
    free(args);
    return 0;
}

/* ---------- embedded server API (see server_api.h) ---------- */
ServerCtx *server_ctx_external(SharingService *service, SharingIdentityFn verify, void *verify_ctx) {
    ServerCtx *ctx = xcalloc(1, sizeof(ServerCtx));
    ctx->external = 1;
    ctx->service = service;
    ctx->verify = verify;
    ctx->verify_ctx = verify_ctx;
    return ctx;
}

void server_ctx_free(ServerCtx *ctx) {
    free(ctx);
}

int server_handle_socket(ServerCtx *ctx, void *socket_handle) {
    Conn *c = xcalloc(1, sizeof(Conn));
    c->sock = (SOCKET)(uintptr_t)socket_handle;
    handle_connection(ctx, c);
    closesocket(c->sock);
    free(c);
    return 0;
}

/* ---------- startup helpers (console output is English UTF-8) ---------- */
static void write_out(const char *s) {
    fwrite(s, 1, strlen(s), stdout);
}
static void write_err(const char *s) {
    fwrite(s, 1, strlen(s), stderr);
}
static void fatal(const char *prefix, const char *detail) {
    char buf[2048];
    snprintf(buf, sizeof(buf), "error: %s%s%s\n", prefix, detail ? ": " : "", detail ? detail : "");
    write_err(buf);
    fflush(stderr);
}
static wchar_t *env_get_w(const wchar_t *name, int *present) {
    SetLastError(0);
    DWORD n = GetEnvironmentVariableW(name, NULL, 0);
    if (n == 0) {
        DWORD err = GetLastError();
        *present = (err != ERROR_ENVVAR_NOT_FOUND);
        return xwcsdup(L"");
    }
    wchar_t *buf = xmalloc(((size_t)n + 1) * sizeof(wchar_t));
    DWORD got = GetEnvironmentVariableW(name, buf, n + 1);
    if (got == 0) { free(buf); *present = 1; return xwcsdup(L""); }
    *present = 1;
    return buf;
}
static wchar_t *expand_user_w(const wchar_t *p) {
    if (p[0] != L'~' || !(p[1] == 0 || p[1] == L'\\' || p[1] == L'/')) return xwcsdup(p);
    int present = 0;
    wchar_t *home = env_get_w(L"USERPROFILE", &present);
    if (!present || home[0] == 0) {
        free(home);
        home = env_get_w(L"HOME", &present);
    }
    if (!present || home[0] == 0) { free(home); return xwcsdup(p); }
    size_t hl = wcslen(home), rl = wcslen(p + 1);
    wchar_t *out = xmalloc((hl + rl + 1) * sizeof(wchar_t));
    memcpy(out, home, hl * sizeof(wchar_t));
    memcpy(out + hl, p + 1, (rl + 1) * sizeof(wchar_t));
    free(home);
    return out;
}
static int parse_port_w(const wchar_t *s, int *out) {
    if (!s || !s[0]) return 0;
    long v = 0;
    for (size_t i = 0; s[i]; i++) {
        if (s[i] < L'0' || s[i] > L'9') return 0;
        v = v * 10 + (long)(s[i] - L'0');
        if (v > 65535) return 0;
    }
    *out = (int)v;
    return 1;
}
static void print_usage(void) {
    static const char usage[] =
        "FinEdu sharing test server (C build)\n"
        "usage: finedu_sharing_test_server_c.exe [--port N] [--accounts PATH] [--root PATH] [--session TOKEN]\n"
        "environment: FINEDU_TEST_SERVER_PORT, FINEDU_TEST_SERVER_ACCOUNTS, FINEDU_TEST_SERVER_ROOT, FINEDU_TEST_SERVER_SESSION\n";
    write_out(usage);
    fflush(stdout);
}
static int opt_match(const wchar_t *arg, const wchar_t *name, const wchar_t **inline_val) {
    size_t n = wcslen(name);
    if (wcsncmp(arg, name, n) != 0) return 0;
    if (arg[n] == 0) { *inline_val = NULL; return 1; }
    if (arg[n] == L'=') { *inline_val = arg + n + 1; return 1; }
    return 0;
}
int main(void) {
    SetConsoleOutputCP(CP_UTF8);
    SetConsoleCP(CP_UTF8);
    crypto_global_init();
    sqlite3_initialize();

    int argc = 0;
    wchar_t **argv = CommandLineToArgvW(GetCommandLineW(), &argc);
    if (!argv) {
        fatal("cannot parse command line", NULL);
        return 1;
    }
    int have_port = 0, have_accounts = 0, have_root = 0, have_session = 0;
    wchar_t *port_s = NULL, *accounts_s = NULL, *root_s = NULL, *session_s = NULL;
    int parse_ok = 1;
    for (int i = 1; i < argc && parse_ok; i++) {
        const wchar_t *arg = argv[i];
        const wchar_t *inline_val = NULL;
        if (wcscmp(arg, L"--help") == 0 || wcscmp(arg, L"-h") == 0) {
            print_usage();
            LocalFree(argv);
            return 0;
        }
        const wchar_t *names[4] = { L"--port", L"--accounts", L"--root", L"--session" };
        int matched = -1;
        for (int k = 0; k < 4; k++) {
            if (opt_match(arg, names[k], &inline_val)) { matched = k; break; }
        }
        if (matched < 0) {
            char *au = wide_to_utf8(arg);
            char msg[512];
            snprintf(msg, sizeof(msg), "unknown argument: %s", au ? au : "");
            free(au);
            fatal(msg, NULL);
            parse_ok = 0;
            break;
        }
        const wchar_t *val = inline_val;
        if (!val) {
            if (i + 1 >= argc) {
                char *au = wide_to_utf8(arg);
                char msg[512];
                snprintf(msg, sizeof(msg), "missing value for %s", au ? au : "");
                free(au);
                fatal(msg, NULL);
                parse_ok = 0;
                break;
            }
            val = argv[++i];
        }
        if (matched == 0) { free(port_s); port_s = xwcsdup(val); have_port = 1; }
        else if (matched == 1) { free(accounts_s); accounts_s = xwcsdup(val); have_accounts = 1; }
        else if (matched == 2) { free(root_s); root_s = xwcsdup(val); have_root = 1; }
        else { free(session_s); session_s = xwcsdup(val); have_session = 1; }
    }
    LocalFree(argv);
    if (!parse_ok) {
        free(port_s); free(accounts_s); free(root_s); free(session_s);
        return 2;
    }
    int present = 0;
    wchar_t *local_app = env_get_w(L"LOCALAPPDATA", &present);
    if (!present || local_app[0] == 0) {
        free(local_app);
        local_app = xwcsdup(L".");
    }
    /* ports */
    wchar_t *env_port = env_get_w(L"FINEDU_TEST_SERVER_PORT", &present);
    if (!have_port && present) {
        port_s = env_port;
        have_port = 1;
        env_port = NULL;
    }
    free(env_port);
    int port = 8791;
    if (have_port) {
        if (!parse_port_w(port_s, &port)) {
            char *pu = wide_to_utf8(port_s);
            char msg[256];
            snprintf(msg, sizeof(msg), "invalid port: %s (expected 0-65535)", pu ? pu : "");
            free(pu);
            fatal(msg, NULL);
            free(port_s); free(accounts_s); free(root_s); free(session_s); free(local_app);
            return 2;
        }
    }
    /* accounts path */
    wchar_t *env_accounts = env_get_w(L"FINEDU_TEST_SERVER_ACCOUNTS", &present);
    if (!have_accounts && present) {
        accounts_s = env_accounts;
        have_accounts = 1;
        env_accounts = NULL;
    }
    free(env_accounts);
    wchar_t *accounts_display;
    if (have_accounts) accounts_display = expand_user_w(accounts_s);
    else {
        wchar_t *app_dir = wcs_join(local_app, L"FinEduApp");
        accounts_display = wcs_join(app_dir, L"account.sqlite3");
        free(app_dir);
    }
    free(accounts_s); accounts_s = NULL;
    if (accounts_display[0] == 0) {
        fatal("account database not found", "(empty path); use --accounts to specify it");
        free(accounts_display); free(port_s); free(root_s); free(session_s); free(local_app);
        return 1;
    }
    wchar_t *accounts_abs = full_path_w(accounts_display);
    /* root path */
    wchar_t *env_root = env_get_w(L"FINEDU_TEST_SERVER_ROOT", &present);
    if (!have_root && present) {
        root_s = env_root;
        have_root = 1;
        env_root = NULL;
    }
    free(env_root);
    wchar_t *root_expanded;
    if (have_root) root_expanded = expand_user_w(root_s);
    else {
        wchar_t *app_dir = wcs_join(local_app, L"FinEduApp");
        root_expanded = wcs_join(app_dir, L"sharing-test-server");
        free(app_dir);
    }
    free(root_s); root_s = NULL;
    if (root_expanded[0] == 0) {
        fatal("invalid --root", "path is empty");
        free(root_expanded); free(accounts_display); free(accounts_abs);
        free(port_s); free(session_s); free(local_app);
        return 2;
    }
    wchar_t *root_abs = full_path_w(root_expanded);
    free(root_expanded);
    wchar_t *target_dir = wcs_join(root_abs, L"sharing");
    wchar_t *target_real = NULL;
    if (!realpath_win(target_dir, &target_real)) target_real = xwcsdup(target_dir);
    wchar_t *real_app_dir = wcs_join(local_app, L"FinEduApp");
    wchar_t *real_sharing_path = wcs_join(real_app_dir, L"sharing");
    wchar_t *real_sharing_real = NULL;
    if (!realpath_win(real_sharing_path, &real_sharing_real)) real_sharing_real = xwcsdup(real_sharing_path);
    if (path_is_inside_or_equal(real_sharing_real, target_real)) {
        fatal("storage directory must not be the real FinEdu sharing directory; choose another --root", NULL);
        free(target_dir); free(target_real); free(real_app_dir); free(real_sharing_path); free(real_sharing_real);
        free(accounts_display); free(accounts_abs); free(port_s); free(session_s); free(local_app); free(root_abs);
        return 1;
    }
    free(real_app_dir); free(real_sharing_path); free(real_sharing_real);
    /* account database must already exist; never create it */
    DWORD acc_attrs = GetFileAttributesW(accounts_abs);
    if (acc_attrs == INVALID_FILE_ATTRIBUTES || (acc_attrs & FILE_ATTRIBUTE_DIRECTORY)) {
        char *au = wide_to_utf8(accounts_display);
        char msg[2048];
        snprintf(msg, sizeof(msg), "account database not found: %s (use --accounts to specify it)", au ? au : "");
        free(au);
        fatal(msg, NULL);
        free(target_dir); free(target_real);
        free(accounts_display); free(accounts_abs); free(port_s); free(session_s); free(local_app); free(root_abs);
        return 1;
    }
    /* session token */
    wchar_t *env_session = env_get_w(L"FINEDU_TEST_SERVER_SESSION", &present);
    if (!have_session && present && env_session[0] != 0) {
        session_s = env_session;
        have_session = 1;
        env_session = NULL;
    }
    free(env_session);
    char *session_u8 = NULL;
    if (have_session && session_s) {
        session_u8 = wide_to_utf8(session_s);
        if (!session_u8) session_u8 = xstrdup("");
        free(session_s); session_s = NULL;
    } else {
        unsigned char raw[24];
        random_bytes(raw, sizeof(raw));
        session_u8 = base64url_encode(raw, sizeof(raw));
    }
    /* listen socket */
    WSADATA wsa;
    if (WSAStartup(MAKEWORD(2, 2), &wsa) != 0) {
        fatal("Winsock initialization failed", NULL);
        free(session_u8); free(target_dir); free(target_real);
        free(accounts_display); free(accounts_abs); free(port_s); free(local_app); free(root_abs);
        return 1;
    }
    SOCKET ls = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
    if (ls == INVALID_SOCKET) {
        char msg[128];
        snprintf(msg, sizeof(msg), "cannot create listening socket (Winsock error %d)", WSAGetLastError());
        fatal(msg, NULL);
        WSACleanup();
        free(session_u8); free(target_dir); free(target_real);
        free(accounts_display); free(accounts_abs); free(port_s); free(local_app); free(root_abs);
        return 1;
    }
    BOOL reuse = TRUE;
    setsockopt(ls, SOL_SOCKET, SO_REUSEADDR, (const char *)&reuse, sizeof(reuse));
    struct sockaddr_in addr;
    memset(&addr, 0, sizeof(addr));
    addr.sin_family = AF_INET;
    addr.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
    addr.sin_port = htons((unsigned short)port);
    if (bind(ls, (struct sockaddr *)&addr, sizeof(addr)) == SOCKET_ERROR) {
        int werr = WSAGetLastError();
        const char *why = "Winsock error";
        if (werr == WSAEADDRINUSE) why = "address already in use";
        else if (werr == WSAEACCES) why = "port already in use or access denied (excluded port)";
        char msg[256];
        snprintf(msg, sizeof(msg), "cannot bind to 127.0.0.1:%d (%s, Winsock error %d)", port, why, werr);
        fatal(msg, NULL);
        closesocket(ls); WSACleanup();
        free(session_u8); free(target_dir); free(target_real);
        free(accounts_display); free(accounts_abs); free(port_s); free(local_app); free(root_abs);
        return 1;
    }
    if (listen(ls, SOMAXCONN) == SOCKET_ERROR) {
        char msg[256];
        snprintf(msg, sizeof(msg), "cannot listen on 127.0.0.1:%d (Winsock error %d)", port, WSAGetLastError());
        fatal(msg, NULL);
        closesocket(ls); WSACleanup();
        free(session_u8); free(target_dir); free(target_real);
        free(accounts_display); free(accounts_abs); free(port_s); free(local_app); free(root_abs);
        return 1;
    }
    /* load account names (read-only) and sharing storage */
    Auth *auth = auth_create(accounts_abs);
    auth_load(auth);
    SharingService *service = xcalloc(1, sizeof(SharingService));
    sharing_init(service, target_dir);
    sharing_load(service);
    ServerCtx ctx;
    memset(&ctx, 0, sizeof(ctx));
    ctx.session = session_u8;
    ctx.session_len = strlen(session_u8);
    ctx.auth = auth;
    ctx.service = service;
    /* English UTF-8 banner (always ASCII-safe labels and values) */
    char port_buf[16];
    snprintf(port_buf, sizeof(port_buf), "%d", port);
    char *acc_print = wide_to_utf8(accounts_display);
    char *store_print = wide_to_utf8(target_real);
    StrBuf banner;
    sb_init(&banner);
    sb_append_cstr(&banner, "FinEdu sharing test server (C build)\n");
    sb_append_cstr(&banner, "  base URL      : http://127.0.0.1:");
    sb_append_cstr(&banner, port_buf);
    sb_append_cstr(&banner, "/sharing/v1\n");
    sb_append_cstr(&banner, "  bind address  : 127.0.0.1:");
    sb_append_cstr(&banner, port_buf);
    sb_append_cstr(&banner, "\n  session token : ");
    sb_append_cstr(&banner, session_u8);
    sb_append_cstr(&banner, "\n  account store : ");
    sb_append_cstr(&banner, acc_print ? acc_print : "");
    sb_append_cstr(&banner, " (read-only)\n  storage root  : ");
    sb_append_cstr(&banner, store_print ? store_print : "");
    sb_append_cstr(&banner, "\n  press Ctrl+C to stop\n");
    fwrite(banner.data, 1, banner.len, stdout);
    fflush(stdout);
    sb_free(&banner);
    free(acc_print); free(store_print);
    /* accept loop */
    for (;;) {
        SOCKET cs = accept(ls, NULL, NULL);
        if (cs == INVALID_SOCKET) {
            int werr = WSAGetLastError();
            if (werr == WSAEINTR) continue;
            continue;
        }
        DWORD tmo = 60000;
        setsockopt(cs, SOL_SOCKET, SO_RCVTIMEO, (const char *)&tmo, sizeof(tmo));
        setsockopt(cs, SOL_SOCKET, SO_SNDTIMEO, (const char *)&tmo, sizeof(tmo));
        ConnThreadArgs *args = xmalloc(sizeof(ConnThreadArgs));
        args->sock = cs;
        args->ctx = &ctx;
        HANDLE th = CreateThread(NULL, 0, conn_thread, args, 0, NULL);
        if (th) CloseHandle(th);
        else { closesocket(cs); free(args); }
    }
    return 0;
}
