/* Minimal HTTP/1.1 service for the FinEdu online authority (Winsock, thread per connection). */
#include "server.h"
#include "json.h"
#include "tokens.h"
#include "ed25519.h"

#include <winsock2.h>
#include <ws2tcpip.h>
#include <time.h>

#define MAX_HEADER_BYTES 32768
#define MAX_BODY_BYTES 16384

typedef struct {
    AuthorityServer *srv;
    SOCKET sock;
} ConnCtx;

typedef struct {
    AuthorityServer *srv;
    char method[16];
    const char *path;
    size_t path_len;
    const char *raw;
    size_t header_end; /* offset of first body byte */
    int body_ok;
    const char *body;
    size_t body_len;
} Req;

static int64_t now_seconds(void)
{
    return (int64_t)time(NULL);
}

static const char *reason_phrase(int status)
{
    switch (status) {
    case 200: return "OK";
    case 201: return "Created";
    case 400: return "Bad Request";
    case 401: return "Unauthorized";
    case 403: return "Forbidden";
    case 404: return "Not Found";
    case 405: return "Method Not Allowed";
    case 409: return "Conflict";
    case 413: return "Payload Too Large";
    case 422: return "Unprocessable Entity";
    case 500: return "Internal Server Error";
    default: return "OK";
    }
}

static void set_error(Buf *out, int *status, int code, const char *detail)
{
    *status = code;
    buf_putc(out, '{');
    buf_puts(out, "\"detail\":");
    buf_json_str(out, detail, strlen(detail));
    buf_putc(out, '}');
}

static int send_all(SOCKET s, const char *data, size_t len)
{
    size_t sent = 0;
    while (sent < len) {
        int n = send(s, data + sent, (int)(len - sent > 0x7fffffff ? 0x7fffffff : len - sent), 0);
        if (n <= 0) return 0;
        sent += (size_t)n;
    }
    return 1;
}

/* Half-close and drain pending client bytes so a response sent before the whole
   request body was consumed is not lost to a TCP reset. */
static void graceful_close(SOCKET s)
{
    DWORD short_timeout = 500;
    shutdown(s, SD_SEND);
    setsockopt(s, SOL_SOCKET, SO_RCVTIMEO, (const char *)&short_timeout, sizeof(short_timeout));
    for (;;) {
        char sink[4096];
        int r = recv(s, sink, (int)sizeof(sink), 0);
        if (r <= 0) break;
    }
    closesocket(s);
}

static void send_response(SOCKET s, int status, const char *body, size_t len)
{
    char head[512];
    int n = snprintf(head, sizeof(head),
                     "HTTP/1.1 %d %s\r\n"
                     "Content-Type: application/json\r\n"
                     "Content-Length: %llu\r\n"
                     "Cache-Control: no-store\r\n"
                     "Connection: close\r\n\r\n",
                     status, reason_phrase(status), (unsigned long long)len);
    if (n <= 0) return;
    if (!send_all(s, head, (size_t)n)) return;
    if (len) send_all(s, body, len);
}

/* ---------- header helpers ---------- */

static int ascii_lower(int c)
{
    return (c >= 'A' && c <= 'Z') ? c - 'A' + 'a' : c;
}

static int name_eq(const char *a, size_t alen, const char *b)
{
    size_t blen = strlen(b);
    if (alen != blen) return 0;
    for (size_t i = 0; i < alen; i++) {
        if (ascii_lower((unsigned char)a[i]) != ascii_lower((unsigned char)b[i])) return 0;
    }
    return 1;
}

/* Returns 1 when the header is present; value is trimmed and NUL terminated. */
static int header_get(const Req *r, const char *name, char *out, size_t cap)
{
    const char *end = r->raw + r->header_end;
    const char *p = r->raw;
    const char *line_end = NULL;
    /* skip request line */
    while (p < end && *p != '\n') p++;
    if (p < end) p++;
    while (p < end) {
        const char *nl = p;
        while (nl < end && *nl != '\n') nl++;
        line_end = nl;
        if (line_end > p && line_end[-1] == '\r') line_end--;
        if (line_end == p) break;
        {
            const char *colon = p;
            while (colon < line_end && *colon != ':') colon++;
            if (colon < line_end && name_eq(p, (size_t)(colon - p), name)) {
                const char *v = colon + 1;
                const char *vend = line_end;
                while (v < vend && (*v == ' ' || *v == '\t')) v++;
                while (vend > v && (vend[-1] == ' ' || vend[-1] == '\t')) vend--;
                {
                    size_t n = (size_t)(vend - v);
                    if (n >= cap) n = cap - 1;
                    memcpy(out, v, n);
                    out[n] = '\0';
                }
                return 1;
            }
        }
        p = nl < end ? nl + 1 : end;
    }
    return 0;
}

static int is_decimal(const char *s, size_t len)
{
    if (len == 0) return 0;
    for (size_t i = 0; i < len; i++) {
        if (s[i] < '0' || s[i] > '9') return 0;
    }
    return 1;
}

/* ---------- request body helpers ---------- */

static JVal *parse_json_body(const Req *r)
{
    if (!r->body_ok || !r->body) return NULL;
    return json_parse(r->body, r->body_len);
}

static int json_string(const JVal *v, const char **s, size_t *n)
{
    if (!v || v->type != J_STR) return 0;
    *s = v->str;
    *n = v->slen;
    return 1;
}

static void admin_forbidden(Buf *out, int *status)
{
    set_error(out, status, 403, "forbidden");
}

/* ---------- route handlers ---------- */

static void handle_health(AuthorityServer *srv, Buf *out, int *status)
{
    *status = 200;
    buf_puts(out, "{\"ok\":true,\"issuer\":");
    buf_json_str(out, srv->issuer, strlen(srv->issuer));
    buf_puts(out, ",\"kid\":");
    buf_json_str(out, srv->kid, strlen(srv->kid));
    buf_puts(out, ",\"epoch\":");
    buf_i64(out, store_epoch(&srv->store));
    buf_putc(out, '}');
}

static void handle_create_user(const Req *r, Buf *out, int *status)
{
    static const char *const required[] = { "login", "role" };
    static const char *const optional[] = { "org" };
    JVal *root;
    const JVal *vlogin, *vrole, *vorg;
    const char *login = NULL, *role = NULL, *org = NULL;
    size_t login_len = 0, role_len = 0, org_len = 0;
    CreatedUser created;
    int rc;

    root = parse_json_body(r);
    if (!root) {
        set_error(out, status, 400, "invalid request");
        return;
    }
    if (!json_exact_keys(root, required, 2, optional, 1)) {
        json_free(root);
        set_error(out, status, 400, "invalid request");
        return;
    }
    vlogin = json_get(root, "login");
    vrole = json_get(root, "role");
    vorg = json_get(root, "org");
    if (!json_string(vlogin, &login, &login_len)) login_len = 0;
    if (!json_string(vrole, &role, &role_len)) role_len = 0;
    if (vorg && !json_string(vorg, &org, &org_len)) {
        json_free(root);
        set_error(out, status, 422, "invalid request");
        return;
    }
    rc = store_create_user(&r->srv->store, login, login_len, role, role_len, org, org_len,
                           now_seconds(), &created);
    json_free(root);
    switch (rc) {
    case ST_OK:
        *status = 201;
        buf_puts(out, "{\"userId\":");
        buf_json_str(out, created.user_id, strlen(created.user_id));
        buf_puts(out, ",\"login\":");
        buf_json_str(out, created.login, created.login_len);
        buf_puts(out, ",\"role\":");
        buf_json_str(out, created.role, strlen(created.role));
        buf_puts(out, ",\"org\":");
        buf_json_str(out, created.org, strlen(created.org));
        buf_puts(out, ",\"status\":\"active\"}");
        break;
    case ST_ERR_IDENTITY:
        set_error(out, status, 409, "user already exists");
        break;
    case ST_ERR_INTERNAL:
        set_error(out, status, 500, "internal error");
        break;
    default:
        set_error(out, status, 422, "invalid request");
        break;
    }
}

static void handle_list_users(const Req *r, Buf *out, int *status)
{
    Buf users;
    int rc;
    buf_init(&users);
    rc = store_list_users(&r->srv->store, now_seconds(), &users);
    if (rc != ST_OK) {
        buf_free(&users);
        set_error(out, status, 500, "internal error");
        return;
    }
    *status = 200;
    /* users ends with "]}"; replace the final '}' with ,"epoch":N} */
    if (users.len >= 1 && users.data[users.len - 1] == '}') {
        buf_append(out, users.data, users.len - 1);
        buf_puts(out, ",\"epoch\":");
        buf_i64(out, store_epoch(&r->srv->store));
        buf_putc(out, '}');
    } else {
        buf_append(out, users.data, users.len);
    }
    buf_free(&users);
}

static void handle_create_enrollment(const Req *r, Buf *out, int *status)
{
    static const char *const required[] = { "userId" };
    static const char *const optional[] = { "ttlSeconds" };
    JVal *root;
    const JVal *vuser, *vttl;
    const char *user_id = NULL;
    size_t user_len = 0;
    int has_ttl = 0;
    int64_t ttl = 0;
    CreatedEnrollment created;
    int rc;

    root = parse_json_body(r);
    if (!root) {
        set_error(out, status, 400, "invalid request");
        return;
    }
    if (!json_exact_keys(root, required, 1, optional, 1)) {
        json_free(root);
        set_error(out, status, 400, "invalid request");
        return;
    }
    vuser = json_get(root, "userId");
    vttl = json_get(root, "ttlSeconds");
    if (vuser->type != J_STR) {
        json_free(root);
        set_error(out, status, 404, "unknown user");
        return;
    }
    json_string(vuser, &user_id, &user_len);
    if (vttl) {
        if (vttl->type != J_INT) {
            json_free(root);
            set_error(out, status, 422, "invalid request");
            return;
        }
        has_ttl = 1;
        ttl = (int64_t)vttl->inum;
    }
    {
        char *uid = xstrndup(user_id, user_len);
        rc = store_create_enrollment(&r->srv->store, uid, has_ttl, ttl, now_seconds(), &created);
        json_free(root);
        if (rc == ST_OK) {
            *status = 201;
            buf_puts(out, "{\"code\":");
            buf_json_str(out, created.code, strlen(created.code));
            buf_puts(out, ",\"userId\":");
            buf_json_str(out, uid, strlen(uid));
            buf_puts(out, ",\"expiresAt\":");
            buf_i64(out, created.expires_at);
            buf_putc(out, '}');
            free(uid);
            return;
        }
        if (rc == ST_ERR_IDENTITY) set_error(out, status, 404, "unknown user");
        else if (rc == ST_ERR_INTERNAL) set_error(out, status, 500, "internal error");
        else set_error(out, status, 422, "invalid request");
        free(uid);
        return;
    }
}

static void handle_revoke(const Req *r, Buf *out, int *status)
{
    static const char *const required[] = { "targetType", "targetId" };
    static const char *const optional[] = { "reason" };
    JVal *root;
    const JVal *vtype, *vid, *vreason;
    const char *ttype = NULL, *tid = NULL, *reason = "";
    size_t ttype_len = 0, tid_len = 0, reason_len = 0;
    int64_t epoch = 0;
    int rc;

    root = parse_json_body(r);
    if (!root) {
        set_error(out, status, 400, "invalid request");
        return;
    }
    if (!json_exact_keys(root, required, 2, optional, 1)) {
        json_free(root);
        set_error(out, status, 400, "invalid request");
        return;
    }
    vtype = json_get(root, "targetType");
    vid = json_get(root, "targetId");
    vreason = json_get(root, "reason");
    if (!json_string(vtype, &ttype, &ttype_len)) ttype_len = 0;
    if (!json_string(vid, &tid, &tid_len)) tid_len = 0;
    if (vreason) {
        if (!json_string(vreason, &reason, &reason_len)) {
            json_free(root);
            set_error(out, status, 422, "invalid request");
            return;
        }
    }
    rc = store_revoke(&r->srv->store, ttype ? ttype : "", ttype_len, tid ? tid : "", tid_len,
                      reason ? reason : "", reason_len, now_seconds(), &epoch);
    json_free(root);
    switch (rc) {
    case ST_OK:
        *status = 200;
        buf_puts(out, "{\"epoch\":");
        buf_i64(out, epoch);
        buf_putc(out, '}');
        break;
    case ST_ERR_IDENTITY:
        set_error(out, status, 404, "unknown target");
        break;
    case ST_ERR_INTERNAL:
        set_error(out, status, 500, "internal error");
        break;
    default:
        set_error(out, status, 422, "invalid request");
        break;
    }
}

static void handle_enroll(const Req *r, Buf *out, int *status)
{
    static const char *const required[] = { "code", "deviceSecret" };
    static const char *const optional[] = { "label" };
    JVal *root;
    const JVal *vcode, *vsecret, *vlabel;
    const char *code = NULL, *secret = NULL, *label = "";
    size_t code_len = 0, secret_len = 0, label_len = 0;
    Enrolled enrolled;
    char token[1024];
    int rc;

    root = parse_json_body(r);
    if (!root) {
        set_error(out, status, 400, "invalid request");
        return;
    }
    if (!json_exact_keys(root, required, 2, optional, 1)) {
        json_free(root);
        set_error(out, status, 400, "invalid request");
        return;
    }
    vcode = json_get(root, "code");
    vsecret = json_get(root, "deviceSecret");
    vlabel = json_get(root, "label");
    if (!json_string(vcode, &code, &code_len)) code_len = 0;
    if (!json_string(vsecret, &secret, &secret_len)) secret_len = 0;
    if (vlabel) {
        if (!json_string(vlabel, &label, &label_len)) label_len = 0;
    }
    rc = store_enroll(&r->srv->store, code ? code : "", code_len, secret ? secret : "", secret_len,
                      label ? label : "", label_len, now_seconds(), &enrolled);
    json_free(root);
    if (rc == ST_ERR_ENROLL) {
        set_error(out, status, 403, "enrollment rejected");
        return;
    }
    if (rc != ST_OK) {
        set_error(out, status, rc == ST_ERR_INTERNAL ? 500 : 422,
                  rc == ST_ERR_INTERNAL ? "internal error" : "invalid request");
        return;
    }
    if (!tokens_sign_binding(r->srv->seed, r->srv->issuer, r->srv->kid, enrolled.user_id,
                             enrolled.device_id, enrolled.role, enrolled.iat, token, sizeof(token))) {
        set_error(out, status, 500, "internal error");
        return;
    }
    *status = 201;
    buf_puts(out, "{\"binding\":");
    buf_json_str(out, token, strlen(token));
    buf_puts(out, ",\"issuer\":");
    buf_json_str(out, r->srv->issuer, strlen(r->srv->issuer));
    buf_puts(out, ",\"keyId\":");
    buf_json_str(out, r->srv->kid, strlen(r->srv->kid));
    buf_puts(out, ",\"deviceId\":");
    buf_json_str(out, enrolled.device_id, strlen(enrolled.device_id));
    buf_puts(out, ",\"userId\":");
    buf_json_str(out, enrolled.user_id, strlen(enrolled.user_id));
    buf_puts(out, ",\"role\":");
    buf_json_str(out, enrolled.role, strlen(enrolled.role));
    buf_putc(out, '}');
}

static void device_credentials(const Req *r, char *device_id, size_t dcap, char *secret, size_t scap)
{
    device_id[0] = '\0';
    secret[0] = '\0';
    header_get(r, "X-Device-Id", device_id, dcap);
    header_get(r, "X-Device-Secret", secret, scap);
}

static void handle_authorize(const Req *r, Buf *out, int *status)
{
    char device_id[128], secret[600];
    Identity id;
    int64_t moment, ttl, expires, access_expires, access_ttl, epoch;
    char token[1024], access[1024];

    device_credentials(r, device_id, sizeof(device_id), secret, sizeof(secret));
    if (!store_identify(&r->srv->store, device_id, secret, &id)) {
        set_error(out, status, 401, "device authentication failed");
        return;
    }
    if (!id.active) {
        set_error(out, status, 403, "device is not active");
        return;
    }
    moment = now_seconds();
    if (!store_touch_device(&r->srv->store, id.device_id, moment)) {
        set_error(out, status, 500, "internal error");
        return;
    }
    ttl = strcmp(id.role, "teacher") == 0 ? r->srv->ttl_teacher : r->srv->ttl_student;
    access_ttl = r->srv->ttl_access > 0 ? r->srv->ttl_access : 900;
    expires = moment + ttl;
    access_expires = moment + access_ttl;
    epoch = store_epoch(&r->srv->store);
    /* The offline license carries two distinct windows: a short online window
       (exp) and the longer offline allowance (offlineUntil). Online APIs use the
       separate short-lived access token, never the offline license. */
    if (!tokens_sign_license(r->srv->seed, r->srv->issuer, r->srv->kid, id.user_id, id.device_id,
                             id.role, moment, moment, access_expires, expires, epoch,
                             token, sizeof(token)) ||
        !tokens_sign_access(r->srv->seed, r->srv->issuer, r->srv->kid, id.user_id, id.device_id,
                            id.role, moment, moment, access_expires, epoch, access, sizeof(access))) {
        set_error(out, status, 500, "internal error");
        return;
    }
    *status = 200;
    buf_puts(out, "{\"license\":");
    buf_json_str(out, token, strlen(token));
    buf_puts(out, ",\"accessToken\":");
    buf_json_str(out, access, strlen(access));
    buf_puts(out, ",\"expiresAt\":");
    buf_i64(out, expires);
    buf_puts(out, ",\"offlineExpiresAt\":");
    buf_i64(out, expires);
    buf_puts(out, ",\"accessExpiresAt\":");
    buf_i64(out, access_expires);
    buf_puts(out, ",\"epoch\":");
    buf_i64(out, epoch);
    buf_putc(out, '}');
}

static void handle_status(const Req *r, Buf *out, int *status)
{
    char device_id[128], secret[600];
    Identity id;
    device_credentials(r, device_id, sizeof(device_id), secret, sizeof(secret));
    if (!store_identify(&r->srv->store, device_id, secret, &id)) {
        set_error(out, status, 401, "device authentication failed");
        return;
    }
    *status = 200;
    buf_puts(out, "{\"active\":");
    buf_puts(out, id.active ? "true" : "false");
    buf_puts(out, ",\"epoch\":");
    buf_i64(out, store_epoch(&r->srv->store));
    if (!id.active) {
        buf_puts(out, ",\"reason\":");
        buf_json_str(out, id.reason, strlen(id.reason));
    }
    buf_putc(out, '}');
}

/* ---------- dispatch ---------- */

static int admin_check(const Req *r, AuthorityServer *srv)
{
    char supplied[512];
    if (!header_get(r, "X-Authority-Admin", supplied, sizeof(supplied)) || !supplied[0]) return 0;
    if (srv->admin_token[0]) {
        return ct_equal(supplied, strlen(supplied), srv->admin_token, strlen(srv->admin_token));
    }
    {
        char stored[128];
        if (store_get_admin_token_hash(&srv->store, stored, sizeof(stored))) {
            return store_verify_admin_token(stored, supplied);
        }
    }
    return 0;
}

static int path_is(const Req *r, const char *expected)
{
    size_t n = strlen(expected);
    return r->path_len == n && memcmp(r->path, expected, n) == 0;
}

static void dispatch(const Req *r, Buf *out, int *status)
{
    int admin_ok = 0;
    AuthorityServer *srv = r->srv;

    if (strcmp(r->method, "GET") == 0 && path_is(r, "/health")) {
        handle_health(srv, out, status);
        return;
    }

    if (strcmp(r->method, "GET") == 0 && path_is(r, "/admin/users")) {
        if (admin_check(r, srv)) {
            handle_list_users(r, out, status);
        } else {
            admin_forbidden(out, status);
        }
        return;
    }
    if (strcmp(r->method, "POST") == 0 && path_is(r, "/admin/users")) {
        admin_ok = admin_check(r, srv);
        if (!admin_ok) {
            admin_forbidden(out, status);
            return;
        }
        handle_create_user(r, out, status);
        return;
    }
    if (strcmp(r->method, "POST") == 0 && path_is(r, "/admin/enrollments")) {
        admin_ok = admin_check(r, srv);
        if (!admin_ok) {
            admin_forbidden(out, status);
            return;
        }
        handle_create_enrollment(r, out, status);
        return;
    }
    if (strcmp(r->method, "POST") == 0 && path_is(r, "/admin/revoke")) {
        admin_ok = admin_check(r, srv);
        if (!admin_ok) {
            admin_forbidden(out, status);
            return;
        }
        handle_revoke(r, out, status);
        return;
    }
    if (strcmp(r->method, "POST") == 0 && path_is(r, "/v1/enroll")) {
        handle_enroll(r, out, status);
        return;
    }
    if (strcmp(r->method, "POST") == 0 && path_is(r, "/v1/device/authorize")) {
        handle_authorize(r, out, status);
        return;
    }
    if (strcmp(r->method, "GET") == 0 && path_is(r, "/v1/device/status")) {
        handle_status(r, out, status);
        return;
    }
    set_error(out, status, 404, "Not Found");
}

/* ---------- connection handling ---------- */

static int parse_request_line(const char *raw, size_t header_end, char *method, size_t mcap,
                              const char **path, size_t *path_len)
{
    const char *line_end = raw;
    const char *end = raw + header_end;
    const char *sp1, *sp2;
    while (line_end < end && *line_end != '\r' && *line_end != '\n') line_end++;
    sp1 = memchr(raw, ' ', (size_t)(line_end - raw));
    if (!sp1) return 0;
    sp2 = memchr(sp1 + 1, ' ', (size_t)(line_end - (sp1 + 1)));
    if (!sp2) return 0;
    {
        size_t mlen = (size_t)(sp1 - raw);
        if (mlen == 0 || mlen >= mcap) return 0;
        memcpy(method, raw, mlen);
        method[mlen] = '\0';
    }
    {
        const char *t = sp1 + 1;
        size_t tlen = (size_t)(sp2 - t);
        const char *q = memchr(t, '?', tlen);
        if (q) tlen = (size_t)(q - t);
        *path = t;
        *path_len = tlen;
    }
    return 1;
}

static int handle_socket_impl(AuthorityServer *srv, SOCKET s)
{
    Buf raw;
    Buf out;
    Req req;
    DWORD timeout = 15000;
    int status = 200;
    int got_headers = 0;
    size_t header_end = 0;

    setsockopt(s, SOL_SOCKET, SO_RCVTIMEO, (const char *)&timeout, sizeof(timeout));
    setsockopt(s, SOL_SOCKET, SO_SNDTIMEO, (const char *)&timeout, sizeof(timeout));
    buf_init(&raw);
    buf_init(&out);

    /* read until end of headers */
    while (!got_headers) {
        char tmp[4096];
        int n;
        if (raw.len > MAX_HEADER_BYTES) break;
        n = recv(s, tmp, (int)sizeof(tmp), 0);
        if (n <= 0) break;
        buf_append(&raw, tmp, (size_t)n);
        for (size_t i = 0; i + 3 < raw.len; i++) {
            if (raw.data[i] == '\r' && raw.data[i + 1] == '\n' && raw.data[i + 2] == '\r' &&
                raw.data[i + 3] == '\n') {
                got_headers = 1;
                header_end = i + 4;
                break;
            }
        }
    }
    if (!got_headers || header_end > MAX_HEADER_BYTES) {
        buf_free(&raw);
        buf_free(&out);
        graceful_close(s);
        return 0;
    }

    memset(&req, 0, sizeof(req));
    req.srv = srv;
    req.raw = raw.data;
    req.header_end = header_end;
    if (!parse_request_line(raw.data, header_end, req.method, sizeof(req.method), &req.path,
                            &req.path_len)) {
        set_error(&out, &status, 400, "invalid request");
        send_response(s, status, out.data, out.len);
        goto cleanup;
    }

    /* determine and read the request body */
    req.body_ok = 1;
    if (strcmp(req.method, "POST") == 0) {
        char cl[64];
        char te[64];
        int cl_ok = 0;
        size_t want = 0;
        if (header_get(&req, "Transfer-Encoding", te, sizeof(te))) {
            cl_ok = 0;
        } else if (header_get(&req, "Content-Length", cl, sizeof(cl)) && is_decimal(cl, strlen(cl)) &&
                   strlen(cl) <= 6) {
            want = (size_t)strtoul(cl, NULL, 10);
            if (want <= MAX_BODY_BYTES) cl_ok = 1;
        }
        if (!cl_ok) {
            req.body_ok = 0;
        } else {
            while (raw.len < header_end + want) {
                char tmp[4096];
                size_t remaining = header_end + want - raw.len;
                int n = recv(s, tmp, (int)(remaining < sizeof(tmp) ? remaining : sizeof(tmp)), 0);
                if (n <= 0) {
                    req.body_ok = 0;
                    break;
                }
                buf_append(&raw, tmp, (size_t)n);
            }
        }
        if (req.body_ok) {
            /* the buffer may have moved while reading the body: refresh pointers */
            req.raw = raw.data;
            req.header_end = header_end;
            if (!parse_request_line(raw.data, header_end, req.method, sizeof(req.method), &req.path,
                                    &req.path_len)) {
                set_error(&out, &status, 400, "invalid request");
                send_response(s, status, out.data, out.len);
                goto cleanup;
            }
            req.body = raw.data + header_end;
            req.body_len = raw.len - header_end;
            if (req.body_len > want) req.body_len = want;
        }
    }

    status = 200;
    dispatch(&req, &out, &status);
    if (!out.data) set_error(&out, &status, 500, "internal error");
    send_response(s, status, out.data, out.len);
cleanup:
    buf_free(&raw);
    buf_free(&out);
    graceful_close(s);
    return 0;
}

int authority_handle_socket(AuthorityServer *srv, void *sock_handle)
{
    return handle_socket_impl(srv, (SOCKET)(uintptr_t)sock_handle);
}

static void conn_thread(LPVOID arg)
{
    ConnCtx *ctx = (ConnCtx *)arg;
    AuthorityServer *srv = ctx->srv;
    SOCKET s = ctx->sock;
    free(ctx);
    handle_socket_impl(srv, s);
}

int server_run(AuthorityServer *srv, const char *host, int port)
{
    WSADATA wsa;
    SOCKET ls;
    struct sockaddr_in addr;
    const char *bind_host = (host && host[0]) ? host : "127.0.0.1";
    int one = 1;

    if (WSAStartup(MAKEWORD(2, 2), &wsa) != 0) {
        fputs("error: Winsock initialization failed\n", stderr);
        return 1;
    }
    if (_stricmp(bind_host, "localhost") == 0) bind_host = "127.0.0.1";
    ls = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
    if (ls == INVALID_SOCKET) {
        fputs("error: cannot create listening socket\n", stderr);
        WSACleanup();
        return 1;
    }
    {
        BOOL exclusive = TRUE;
        setsockopt(ls, SOL_SOCKET, SO_EXCLUSIVEADDRUSE, (const char *)&exclusive, sizeof(exclusive));
        (void)one;
    }
    memset(&addr, 0, sizeof(addr));
    addr.sin_family = AF_INET;
    addr.sin_port = htons((unsigned short)port);
    if (InetPtonA(AF_INET, bind_host, &addr.sin_addr) != 1) {
        fprintf(stderr, "error: invalid bind address: %s (IPv4 literal required)\n", bind_host);
        closesocket(ls);
        WSACleanup();
        return 1;
    }
    if (bind(ls, (struct sockaddr *)&addr, sizeof(addr)) != 0) {
        fprintf(stderr, "error: cannot bind %s:%d (code %d)\n", bind_host, port, WSAGetLastError());
        closesocket(ls);
        WSACleanup();
        return 1;
    }
    if (listen(ls, 64) != 0) {
        fprintf(stderr, "error: cannot listen on %s:%d (code %d)\n", bind_host, port, WSAGetLastError());
        closesocket(ls);
        WSACleanup();
        return 1;
    }

    printf("FinEdu authority service (C build, MSVC)\n");
    printf("  base URL      : http://%s:%d\n", bind_host, port);
    printf("  issuer        : %s\n", srv->issuer);
    printf("  key id        : %s\n", srv->kid);
    printf("  press Ctrl+C to stop\n");
    fflush(stdout);

    for (;;) {
        SOCKET cs = accept(ls, NULL, NULL);
        ConnCtx *ctx;
        HANDLE th;
        if (cs == INVALID_SOCKET) {
            if (WSAGetLastError() == WSAEINTR) break;
            continue;
        }
        ctx = (ConnCtx *)xmalloc(sizeof(ConnCtx));
        ctx->srv = srv;
        ctx->sock = cs;
        th = CreateThread(NULL, 0, (LPTHREAD_START_ROUTINE)conn_thread, ctx, 0, NULL);
        if (!th) {
            free(ctx);
            {
                Buf out;
                int st = 500;
                buf_init(&out);
                set_error(&out, &st, 500, "internal error");
                send_response(cs, st, out.data, out.len);
                buf_free(&out);
            }
            closesocket(cs);
            continue;
        }
        CloseHandle(th);
    }
    closesocket(ls);
    WSACleanup();
    return 0;
}
