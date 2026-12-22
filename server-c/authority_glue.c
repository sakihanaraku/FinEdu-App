/* Bridge between the unified server and the authority modules (server-c/authority/).
   Compiled with -include au_prefix.h so every authority symbol is prefixed. */
#include "authority_glue.h"
#include "server.h"
#include "json.h"
#include "tokens.h"
#include "ed25519.h"

#include <time.h>

#define LICENSE_CLOCK_SKEW 120

struct UniAuthority {
    AuthorityServer srv;
};

static void ensure_parent_dir(const char *utf8_path)
{
    wchar_t *wide = NULL;
    int wn = MultiByteToWideChar(CP_UTF8, 0, utf8_path, -1, NULL, 0);
    if (wn <= 0) return;
    wide = (wchar_t *)xmalloc((size_t)wn * sizeof(wchar_t));
    MultiByteToWideChar(CP_UTF8, 0, utf8_path, -1, wide, wn);
    for (wchar_t *p = wide + 1; *p; p++) {
        if (*p == L'\\' || *p == L'/') {
            wchar_t saved = *p;
            *p = L'\0';
            if (wide[0] && !(wide[1] == L':' && wide[2] == L'\0')) CreateDirectoryW(wide, NULL);
            *p = saved;
        }
    }
    free(wide);
}

static int read_file_utf8(const char *path, Buf *out)
{
    wchar_t *wide = NULL;
    int wn = MultiByteToWideChar(CP_UTF8, 0, path, -1, NULL, 0);
    FILE *fp;
    if (wn <= 0) return 0;
    wide = (wchar_t *)xmalloc((size_t)wn * sizeof(wchar_t));
    MultiByteToWideChar(CP_UTF8, 0, path, -1, wide, wn);
    fp = _wfopen(wide, L"rb");
    free(wide);
    if (!fp) return 0;
    for (;;) {
        char tmp[4096];
        size_t n = fread(tmp, 1, sizeof(tmp), fp);
        if (n > 0) buf_append(out, tmp, n);
        if (n < sizeof(tmp)) break;
        if (out->len > 1024 * 1024) break;
    }
    fclose(fp);
    return 1;
}

static int load_signing_key(const char *path, unsigned char seed[32], char *errbuf, size_t errcap)
{
    Buf raw;
    JVal *root;
    const JVal *vseed, *vpub;
    unsigned char pub[32], derived[32];
    size_t seed_len = 0, pub_len = 0;
    int ok = 0;

    buf_init(&raw);
    if (!read_file_utf8(path, &raw)) {
        snprintf(errbuf, errcap, "cannot read signing key file");
        buf_free(&raw);
        return 0;
    }
    root = json_parse(raw.data ? raw.data : "", raw.len);
    buf_free(&raw);
    if (!root || root->type != J_OBJ) {
        snprintf(errbuf, errcap, "signing key file is invalid");
        json_free(root);
        return 0;
    }
    vseed = json_get(root, "seed");
    vpub = json_get(root, "publicKey");
    if (!vseed || vseed->type != J_STR || !vpub || vpub->type != J_STR) {
        snprintf(errbuf, errcap, "signing key file is invalid");
        json_free(root);
        return 0;
    }
    if (b64url_decode(vseed->str, vseed->slen, seed, 32, &seed_len) && seed_len == 32 &&
        b64url_decode(vpub->str, vpub->slen, pub, 32, &pub_len) && pub_len == 32 &&
        ed25519_public_key(seed, derived) && memcmp(pub, derived, 32) == 0) {
        ok = 1;
    } else {
        snprintf(errbuf, errcap, "signing key file is invalid");
    }
    json_free(root);
    return ok;
}

int uni_authority_keygen(const char *out_path, char *errbuf, size_t errcap)
{
    unsigned char seed[32], pub[32];
    char seed_b64[64], pub_b64[64], kid[16];
    Buf doc, summary;
    HANDLE h;
    wchar_t *wide = NULL;
    int wn;
    DWORD written = 0;
    char *text;

    wn = MultiByteToWideChar(CP_UTF8, 0, out_path, -1, NULL, 0);
    if (wn <= 0) {
        snprintf(errbuf, errcap, "invalid output path");
        return 0;
    }
    wide = (wchar_t *)xmalloc((size_t)wn * sizeof(wchar_t));
    MultiByteToWideChar(CP_UTF8, 0, out_path, -1, wide, wn);
    ensure_parent_dir(out_path);
    h = CreateFileW(wide, GENERIC_WRITE, 0, NULL, CREATE_NEW, FILE_ATTRIBUTE_NORMAL, NULL);
    if (h == INVALID_HANDLE_VALUE) {
        DWORD err = GetLastError();
        free(wide);
        if (err == ERROR_FILE_EXISTS || err == ERROR_ALREADY_EXISTS) {
            snprintf(errbuf, errcap, "refusing to overwrite an existing key file");
        } else {
            snprintf(errbuf, errcap, "cannot create key file (code %lu)", (unsigned long)err);
        }
        return 0;
    }
    free(wide);
    if (!ed25519_init()) {
        CloseHandle(h);
        snprintf(errbuf, errcap, "curve initialization failed");
        return 0;
    }
    random_bytes(seed, sizeof(seed));
    if (!ed25519_public_key(seed, pub) || !tokens_key_id(pub, kid)) {
        CloseHandle(h);
        snprintf(errbuf, errcap, "signing key generation failed");
        return 0;
    }
    b64url_encode(seed, sizeof(seed), seed_b64);
    b64url_encode(pub, sizeof(pub), pub_b64);
    buf_init(&doc);
    buf_puts(&doc, "{\"v\":1,\"seed\":");
    buf_json_str(&doc, seed_b64, strlen(seed_b64));
    buf_puts(&doc, ",\"publicKey\":");
    buf_json_str(&doc, pub_b64, strlen(pub_b64));
    buf_puts(&doc, ",\"keyId\":");
    buf_json_str(&doc, kid, strlen(kid));
    buf_puts(&doc, "}");
    WriteFile(h, doc.data, (DWORD)doc.len, &written, NULL);
    CloseHandle(h);
    buf_free(&doc);
    if (written == 0) {
        snprintf(errbuf, errcap, "cannot write key file");
        return 0;
    }
    buf_init(&summary);
    buf_puts(&summary, "{\"publicKey\":");
    buf_json_str(&summary, pub_b64, strlen(pub_b64));
    buf_puts(&summary, ",\"keyId\":");
    buf_json_str(&summary, kid, strlen(kid));
    buf_puts(&summary, "}\n");
    text = buf_detach(&summary);
    fputs(text, stdout);
    fflush(stdout);
    free(text);
    return 1;
}

static void random_admin_token(char out[49])
{
    unsigned char rnd[24];
    random_bytes(rnd, sizeof(rnd));
    hex_lower(rnd, sizeof(rnd), out);
}

UniAuthority *uni_authority_start(const char *db_path, const char *key_path,
                                  const char *issuer, const char *admin_token,
                                  char **generated_token_out, int *admin_source_out,
                                  char *errbuf, size_t errcap)
{
    UniAuthority *a;
    if (generated_token_out) *generated_token_out = NULL;
    if (admin_source_out) *admin_source_out = UNI_ADMIN_DB;
    if (!issuer || !issuer[0] || !text_cp_ok(issuer, strlen(issuer), 1, 64) ||
        text_has_control(issuer, strlen(issuer))) {
        snprintf(errbuf, errcap, "issuer must be 1-64 printable characters");
        return NULL;
    }
    if (admin_token && admin_token[0] && strlen(admin_token) < 16) {
        snprintf(errbuf, errcap, "FINEDU_AUTHORITY_ADMIN_TOKEN must be at least 16 characters");
        return NULL;
    }
    if (!ed25519_init()) {
        snprintf(errbuf, errcap, "curve initialization failed");
        return NULL;
    }
    a = (UniAuthority *)xcalloc(1, sizeof(UniAuthority));
    if (!load_signing_key(key_path, a->srv.seed, errbuf, errcap)) {
        free(a);
        return NULL;
    }
    if (!ed25519_public_key(a->srv.seed, a->srv.public_key) ||
        !tokens_key_id(a->srv.public_key, a->srv.kid)) {
        snprintf(errbuf, errcap, "cannot derive public key");
        free(a);
        return NULL;
    }
    snprintf(a->srv.issuer, sizeof(a->srv.issuer), "%s", issuer);
    a->srv.ttl_teacher = 30 * 86400;
    a->srv.ttl_student = 30 * 86400;
    a->srv.ttl_access = 900;
    if (!store_open(&a->srv.store, db_path, errbuf, errcap)) {
        free(a);
        return NULL;
    }
    {
        char stored[128];
        int has_hash = store_get_admin_token_hash(&a->srv.store, stored, sizeof(stored));
        /* The database hash is the only credential source for admin auth; the
           environment token is used once to initialize an empty database and
           is never allowed to override or revive a rotated hash. */
        a->srv.admin_token[0] = '\0';
        if (has_hash) {
            if (admin_source_out) {
                *admin_source_out = (admin_token && admin_token[0]) ? UNI_ADMIN_ENV_IGNORED : UNI_ADMIN_DB;
            }
        } else if (admin_token && admin_token[0]) {
            if (!store_set_admin_token(&a->srv.store, admin_token, strlen(admin_token),
                                       (int64_t)time(NULL), "env-init")) {
                snprintf(errbuf, errcap, "cannot store admin token hash");
                store_close(&a->srv.store);
                free(a);
                return NULL;
            }
            if (admin_source_out) *admin_source_out = UNI_ADMIN_ENV_INIT;
        } else {
            char token[49];
            random_admin_token(token);
            if (!store_set_admin_token(&a->srv.store, token, strlen(token), (int64_t)time(NULL),
                                       "startup-init")) {
                snprintf(errbuf, errcap, "cannot store admin token hash");
                store_close(&a->srv.store);
                free(a);
                return NULL;
            }
            if (generated_token_out) *generated_token_out = xstrdup(token);
            if (admin_source_out) *admin_source_out = UNI_ADMIN_AUTO_INIT;
        }
    }
    return a;
}

void uni_authority_stop(UniAuthority *a)
{
    if (!a) return;
    store_close(&a->srv.store);
    free(a);
}

int uni_authority_handle_socket(UniAuthority *a, void *sock_handle)
{
    return authority_handle_socket(&a->srv, sock_handle);
}

int uni_authority_set_admin_token(const char *db_path, const char *explicit_token,
                                  char **out_token, char *errbuf, size_t errcap)
{
    Store st;
    char generated[49];
    int ok = 0;
    if (out_token) *out_token = NULL;
    if (!store_open(&st, db_path, errbuf, errcap)) return 0;
    if (explicit_token && explicit_token[0]) {
        if (strlen(explicit_token) < 16) {
            snprintf(errbuf, errcap, "admin token must be at least 16 characters");
            store_close(&st);
            return 0;
        }
        if (store_set_admin_token(&st, explicit_token, strlen(explicit_token),
                                  (int64_t)time(NULL), "cli")) {
            if (out_token) *out_token = xstrdup(explicit_token);
            ok = 1;
        } else {
            snprintf(errbuf, errcap, "cannot store admin token hash");
        }
    } else {
        random_admin_token(generated);
        if (store_set_admin_token(&st, generated, strlen(generated), (int64_t)time(NULL), "cli")) {
            if (out_token) *out_token = xstrdup(generated);
            ok = 1;
        } else {
            snprintf(errbuf, errcap, "cannot store admin token hash");
        }
    }
    store_close(&st);
    return ok;
}

int uni_authority_login_role(UniAuthority *a, const char *login, size_t login_len,
                             char *role, size_t role_cap)
{
    char *name;
    int ok;
    if (!a || !login || !role) return 0;
    name = xstrndup(login, login_len);
    ok = store_login_role(&a->srv.store, name, role, role_cap);
    free(name);
    return ok;
}

/* Organisation id -> sharing space name. "default" keeps the legacy "local"
   space so existing single-organisation deployments are unaffected. */
static void org_to_space(const char *org, char *out, size_t cap)
{
    if (!org || !org[0] || strcmp(org, "default") == 0) {
        snprintf(out, cap, "local");
    } else {
        snprintf(out, cap, "org-%s", org);
    }
}

int uni_authority_login_identity(UniAuthority *a, const char *login, size_t login_len,
                                 char *role, size_t role_cap, char *space, size_t space_cap)
{
    char *name;
    char org[80];
    int ok;
    if (!a || !login || !role || !space) return 0;
    name = xstrndup(login, login_len);
    ok = store_login_identity(&a->srv.store, name, role, role_cap, org, sizeof(org));
    free(name);
    if (ok) org_to_space(org, space, space_cap);
    return ok;
}

const char *uni_authority_issuer(const UniAuthority *a)
{
    return a->srv.issuer;
}

const char *uni_authority_kid(const UniAuthority *a)
{
    return a->srv.kid;
}

static int str_field(const JVal *obj, const char *key, const JVal **out)
{
    const JVal *v = json_get(obj, key);
    if (!v || v->type != J_STR) return 0;
    *out = v;
    return 1;
}

static int int_field(const JVal *obj, const char *key, long long *out)
{
    const JVal *v = json_get(obj, key);
    if (!v || v->type != J_INT) return 0;
    *out = v->inum;
    return 1;
}

int uni_authority_verify_license(UniAuthority *a, const char *token, size_t token_len,
                                 char **login_out, const char **role_out)
{
    char buf[8192];
    size_t body_len = 0, sig_len = 0, payload_len = 0;
    const char *dot;
    unsigned char sig[128], payload[4096];
    JVal *root = NULL;
    const JVal *v_sub, *v_device, *v_role, *v_iss, *v_kid, *v_typ;
    long long v, iat, nbf, exp, offline_until, epoch;
    int64_t now;
    LicenseIdentity ident;
    static const char *const REQUIRED[] = {
        "device", "epoch", "exp", "iat", "iss", "jti", "kid",
        "nbf", "offlineUntil", "role", "sub", "typ", "v"
    };
    const JVal *v_jti;
    int ok = 0;

    if (!a || !token || token_len == 0 || token_len > 8192) return 0;
    if (token_len >= sizeof(buf)) return 0;
    memcpy(buf, token, token_len);
    buf[token_len] = '\0';
    dot = memchr(buf, '.', token_len);
    if (!dot || memchr(dot + 1, '.', token_len - (size_t)(dot + 1 - buf)) != NULL) return 0;
    body_len = (size_t)(dot - buf);
    sig_len = token_len - body_len - 1;
    if (body_len == 0 || sig_len == 0) return 0;
    if (!b64url_decode(dot + 1, sig_len, sig, sizeof(sig), &sig_len) || sig_len != 64) return 0;
    if (!ed25519_verify(a->srv.public_key, (const unsigned char *)buf, body_len, sig)) return 0;
    if (!b64url_decode(buf, body_len, payload, sizeof(payload), &payload_len)) return 0;

    root = json_parse((const char *)payload, payload_len);
    if (!root || root->type != J_OBJ) goto done;
    if (!json_exact_keys(root, REQUIRED, sizeof(REQUIRED) / sizeof(REQUIRED[0]), NULL, 0)) goto done;
    if (!int_field(root, "v", &v) || v != 1) goto done;
    if (!str_field(root, "typ", &v_typ) || !json_str_eq(v_typ, "finedu.license")) goto done;
    if (!str_field(root, "iss", &v_iss) || v_iss->slen != strlen(a->srv.issuer) ||
        memcmp(v_iss->str, a->srv.issuer, v_iss->slen) != 0) goto done;
    if (!str_field(root, "kid", &v_kid) || !json_str_eq(v_kid, a->srv.kid)) goto done;
    if (!str_field(root, "sub", &v_sub) || !text_cp_ok(v_sub->str, v_sub->slen, 1, 80)) goto done;
    if (!str_field(root, "device", &v_device) || !text_cp_ok(v_device->str, v_device->slen, 1, 80)) goto done;
    if (!str_field(root, "jti", &v_jti) || !text_cp_ok(v_jti->str, v_jti->slen, 1, 80)) goto done;
    if (!str_field(root, "role", &v_role)) goto done;
    if (!json_str_eq(v_role, "teacher") && !json_str_eq(v_role, "student")) goto done;
    if (!int_field(root, "iat", &iat) || !int_field(root, "nbf", &nbf) ||
        !int_field(root, "exp", &exp) || !int_field(root, "offlineUntil", &offline_until) ||
        !int_field(root, "epoch", &epoch)) goto done;
    if (epoch < 0) goto done;
    /* exp is the short online window; offlineUntil is an independent (longer)
       offline allowance, capped only to catch obviously bogus values. */
    if (nbf > iat + LICENSE_CLOCK_SKEW || exp <= iat ||
        offline_until <= 0 || offline_until > iat + 400LL * 86400) goto done;
    now = (int64_t)time(NULL);
    if (now < nbf - LICENSE_CLOCK_SKEW || now >= exp) goto done;
    if (!store_license_identity(&a->srv.store, v_device->str, v_sub->str, v_role->str, &ident)) goto done;
    if (!ident.active) goto done;
    *login_out = xstrdup(ident.login);
    *role_out = (strcmp(v_role->str, "teacher") == 0) ? "teacher" : "student";
    ok = 1;
done:
    json_free(root);
    return ok;
}

void uni_authority_set_access_ttl(UniAuthority *a, int64_t seconds)
{
    if (a && seconds > 0) a->srv.ttl_access = seconds;
}

int uni_authority_verify_access(UniAuthority *a, const char *token, size_t token_len,
                                char **login_out, const char **role_out, char **space_out)
{
    char buf[8192];
    size_t body_len = 0, sig_len = 0, payload_len = 0;
    const char *dot;
    unsigned char sig[128], payload[4096];
    JVal *root = NULL;
    const JVal *v_sub, *v_device, *v_role, *v_iss, *v_kid, *v_typ, *v_jti;
    long long v, iat, nbf, exp, epoch;
    int64_t now;
    LicenseIdentity ident;
    char space[96];
    int ok = 0;
    static const char *const REQUIRED[] = {
        "device", "epoch", "exp", "iat", "iss", "jti", "kid",
        "nbf", "role", "sub", "typ", "v"
    };

    if (!a || !token || token_len == 0 || token_len > 8192) return 0;
    if (token_len >= sizeof(buf)) return 0;
    memcpy(buf, token, token_len);
    buf[token_len] = '\0';
    dot = memchr(buf, '.', token_len);
    if (!dot || memchr(dot + 1, '.', token_len - (size_t)(dot + 1 - buf)) != NULL) return 0;
    body_len = (size_t)(dot - buf);
    sig_len = token_len - body_len - 1;
    if (body_len == 0 || sig_len == 0) return 0;
    if (!b64url_decode(dot + 1, sig_len, sig, sizeof(sig), &sig_len) || sig_len != 64) return 0;
    if (!ed25519_verify(a->srv.public_key, (const unsigned char *)buf, body_len, sig)) return 0;
    if (!b64url_decode(buf, body_len, payload, sizeof(payload), &payload_len)) return 0;

    root = json_parse((const char *)payload, payload_len);
    if (!root || root->type != J_OBJ) goto done;
    if (!json_exact_keys(root, REQUIRED, sizeof(REQUIRED) / sizeof(REQUIRED[0]), NULL, 0)) goto done;
    if (!int_field(root, "v", &v) || v != 1) goto done;
    if (!str_field(root, "typ", &v_typ) || !json_str_eq(v_typ, "finedu.access")) goto done;
    if (!str_field(root, "iss", &v_iss) || v_iss->slen != strlen(a->srv.issuer) ||
        memcmp(v_iss->str, a->srv.issuer, v_iss->slen) != 0) goto done;
    if (!str_field(root, "kid", &v_kid) || !json_str_eq(v_kid, a->srv.kid)) goto done;
    if (!str_field(root, "sub", &v_sub) || !text_cp_ok(v_sub->str, v_sub->slen, 1, 80)) goto done;
    if (!str_field(root, "device", &v_device) || !text_cp_ok(v_device->str, v_device->slen, 1, 80)) goto done;
    if (!str_field(root, "jti", &v_jti) || !text_cp_ok(v_jti->str, v_jti->slen, 1, 80)) goto done;
    if (!str_field(root, "role", &v_role)) goto done;
    if (!json_str_eq(v_role, "teacher") && !json_str_eq(v_role, "student")) goto done;
    if (!int_field(root, "iat", &iat) || !int_field(root, "nbf", &nbf) ||
        !int_field(root, "exp", &exp) || !int_field(root, "epoch", &epoch)) goto done;
    if (epoch < 0) goto done;
    if (nbf > iat + LICENSE_CLOCK_SKEW || exp <= iat) goto done;
    now = (int64_t)time(NULL);
    if (now < nbf - LICENSE_CLOCK_SKEW || now >= exp) goto done;
    if (!store_license_identity(&a->srv.store, v_device->str, v_sub->str, v_role->str, &ident)) goto done;
    if (!ident.active) goto done;
    org_to_space(ident.org, space, sizeof(space));
    *login_out = xstrdup(ident.login);
    *role_out = (strcmp(v_role->str, "teacher") == 0) ? "teacher" : "student";
    if (space_out) *space_out = xstrdup(space);
    ok = 1;
done:
    json_free(root);
    return ok;
}
