/* FinEdu online authority service (C / MSVC build).
 *
 *   finedu_authority_c.exe keygen --out signing-key.json
 *   finedu_authority_c.exe serve --db authority.sqlite3 --key signing-key.json --port 8787
 *   finedu_authority_c.exe selftest
 *
 * Admin routes require the X-Authority-Admin header. Its value comes from the
 * FINEDU_AUTHORITY_ADMIN_TOKEN environment variable, never from a command line.
 * The server binds to loopback by default; terminate TLS in front of it for
 * remote deployments.
 */
#include "server.h"
#include "ed25519.h"
#include "json.h"
#include "tokens.h"
#include <shellapi.h>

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

static int cmd_keygen(const char *out_path)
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
        fputs("error: invalid output path\n", stderr);
        return 2;
    }
    wide = (wchar_t *)xmalloc((size_t)wn * sizeof(wchar_t));
    MultiByteToWideChar(CP_UTF8, 0, out_path, -1, wide, wn);
    ensure_parent_dir(out_path);
    h = CreateFileW(wide, GENERIC_WRITE, 0, NULL, CREATE_NEW, FILE_ATTRIBUTE_NORMAL, NULL);
    if (h == INVALID_HANDLE_VALUE) {
        DWORD err = GetLastError();
        free(wide);
        if (err == ERROR_FILE_EXISTS || err == ERROR_ALREADY_EXISTS) {
            fputs("error: refusing to overwrite an existing key file\n", stderr);
        } else {
            fprintf(stderr, "error: cannot create key file (code %lu)\n", (unsigned long)err);
        }
        return 1;
    }
    free(wide);

    random_bytes(seed, sizeof(seed));
    if (!ed25519_public_key(seed, pub) || !tokens_key_id(pub, kid)) {
        CloseHandle(h);
        fputs("error: signing key generation failed\n", stderr);
        return 1;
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
        fputs("error: cannot write key file\n", stderr);
        return 1;
    }

    buf_init(&summary);
    buf_puts(&summary, "{\"publicKey\":");
    buf_json_str(&summary, pub_b64, strlen(pub_b64));
    buf_puts(&summary, ",\"keyId\":");
    buf_json_str(&summary, kid, strlen(kid));
    buf_puts(&summary, "}\n");
    text = buf_detach(&summary);
    fputs(text, stdout);
    free(text);
    return 0;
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

static int cmd_selftest(void)
{
    static const char *seed_hex[] = {
        "9d61b19deffd5a60ba844af492ec2cc44449c5697b326919703bac031cae7f60",
        "4ccd089b28ff96da9db6c346ec114e0f5b8a319f35aba624da8cf6ed4fb8a6fb"
    };
    static const char *pub_hex[] = {
        "d75a980182b10ab7d54bfed3c964073a0ee172f3daa62325af021a68f707511a",
        "3d4017c3e843895a92b70aa74d1b7ebc9c982ccf2ec4968cc0cd55f12af4660c"
    };
    static const char *msg_hex[] = { "", "72" };
    static const char *sig_hex[] = {
        "e5564300c360ac729086e2cc806e828a84877f1eb8e5d974d873e065224901555fb8821590a33bacc61e39701cf9b46bd25bf5f0595bbe24655141438e7a100b",
        "92a009a9f0d4cab8720e820b5f642540a2b27b5416503f8fb3762223ebdb69da085ac1e43e15996e458f3613d0f11d8c387b2eaeb4302aeeb00d291612bb0c00"
    };

    if (!ed25519_init()) {
        fputs("error: curve initialization failed\n", stderr);
        return 1;
    }
    for (int v = 0; v < 2; v++) {
        unsigned char seed[32], pub[32], msg[8], sig[64], got_pub[32], got_sig[64];
        size_t msglen = strlen(msg_hex[v]) / 2;
        for (int i = 0; i < 32; i++) {
            unsigned int b = 0;
            sscanf(seed_hex[v] + 2 * i, "%2x", &b);
            seed[i] = (unsigned char)b;
            sscanf(pub_hex[v] + 2 * i, "%2x", &b);
            pub[i] = (unsigned char)b;
        }
        for (size_t i = 0; i < msglen; i++) {
            unsigned int b = 0;
            sscanf(msg_hex[v] + 2 * i, "%2x", &b);
            msg[i] = (unsigned char)b;
        }
        for (int i = 0; i < 64; i++) {
            unsigned int b = 0;
            sscanf(sig_hex[v] + 2 * i, "%2x", &b);
            sig[i] = (unsigned char)b;
        }
        if (!ed25519_public_key(seed, got_pub) || memcmp(got_pub, pub, 32) != 0) {
            fprintf(stderr, "error: selftest vector %d public key mismatch\n", v + 1);
            return 1;
        }
        if (!ed25519_sign(seed, msg, msglen, got_sig) || memcmp(got_sig, sig, 64) != 0) {
            fprintf(stderr, "error: selftest vector %d signature mismatch\n", v + 1);
            return 1;
        }
        if (!ed25519_verify(pub, msg, msglen, sig)) {
            fprintf(stderr, "error: selftest vector %d verification failed\n", v + 1);
            return 1;
        }
        if (ed25519_verify(pub, msg, msglen == 0 ? 0 : msglen - 1, sig)) {
            /* only meaningful for the non-empty message */
            if (msglen > 0) {
                fprintf(stderr, "error: selftest vector %d accepted tampered message\n", v + 1);
                return 1;
            }
        }
    }
    fputs("selftest ok\n", stdout);
    return 0;
}

static void print_usage(FILE *out)
{
    fputs("FinEdu online authority service (C build)\n"
          "\n"
          "usage:\n"
          "  finedu_authority_c.exe keygen --out <signing-key.json>\n"
          "  finedu_authority_c.exe serve --db <authority.sqlite3> --key <signing-key.json>\n"
          "                              [--host 127.0.0.1] [--port 8787] [--issuer finedu-authority]\n"
          "                              [--access-ttl 900]\n"
          "  finedu_authority_c.exe selftest\n"
          "\n"
          "serve reads the admin token from FINEDU_AUTHORITY_ADMIN_TOKEN (>= 16 characters).\n",
          out);
}

static int cmd_serve(int argc, char **argv)
{
    const char *db_path = NULL, *key_path = NULL, *host = "127.0.0.1", *issuer = "finedu-authority";
    const char *port_text = NULL;
    const char *access_ttl_text = NULL;
    const char *admin_env;
    int port = 8787;
    char errbuf[256];
    AuthorityServer srv;

    for (int i = 0; i < argc; i++) {
        char *arg = argv[i];
        int matched = 0;
        if (strcmp(arg, "--proxy-headers") == 0) {
            matched = 1;
        } else if (strcmp(arg, "--help") == 0 || strcmp(arg, "-h") == 0) {
            print_usage(stdout);
            return 0;
        } else {
            static const char *const names[] = { "--db", "--key", "--host", "--port", "--issuer", "--access-ttl" };
            for (int k = 0; k < 6 && !matched; k++) {
                size_t n = strlen(names[k]);
                const char *val = NULL;
                if (strcmp(arg, names[k]) == 0) {
                    if (i + 1 >= argc) {
                        fprintf(stderr, "error: missing value for %s\n", names[k]);
                        return 2;
                    }
                    val = argv[++i];
                } else if (strncmp(arg, names[k], n) == 0 && arg[n] == '=') {
                    val = arg + n + 1;
                }
                if (val != NULL) {
                    if (k == 0) db_path = val;
                    else if (k == 1) key_path = val;
                    else if (k == 2) host = val;
                    else if (k == 3) port_text = val;
                    else if (k == 4) issuer = val;
                    else access_ttl_text = val;
                    matched = 1;
                }
            }
        }
        if (!matched) {
            fprintf(stderr, "error: unknown argument: %s\n", arg);
            return 2;
        }
    }

    if (!db_path || !db_path[0]) db_path = getenv("FINEDU_AUTHORITY_DB");
    if (!db_path || !db_path[0]) {
        fputs("error: --db is required\n", stderr);
        return 2;
    }
    if (!key_path || !key_path[0]) {
        fputs("error: --key is required\n", stderr);
        return 2;
    }
    if (port_text) {
        char *end = NULL;
        long v = strtol(port_text, &end, 10);
        if (!end || *end != '\0' || v < 1 || v > 65535) {
            fputs("error: --port must be an integer between 1 and 65535\n", stderr);
            return 2;
        }
        port = (int)v;
    }
    if (issuer[0] == '\0' || utf8_count(issuer, strlen(issuer)) > 64 ||
        text_has_control(issuer, strlen(issuer))) {
        fputs("error: issuer must be 1-64 printable characters\n", stderr);
        return 2;
    }
    admin_env = getenv("FINEDU_AUTHORITY_ADMIN_TOKEN");
    if (!admin_env || strlen(admin_env) < 16) {
        fputs("error: FINEDU_AUTHORITY_ADMIN_TOKEN must be at least 16 characters\n", stderr);
        return 2;
    }

    if (!ed25519_init()) {
        fputs("error: curve initialization failed\n", stderr);
        return 2;
    }
    memset(&srv, 0, sizeof(srv));
    if (!load_signing_key(key_path, srv.seed, errbuf, sizeof(errbuf))) {
        fprintf(stderr, "error: %s\n", errbuf);
        return 2;
    }
    if (!ed25519_public_key(srv.seed, srv.public_key) || !tokens_key_id(srv.public_key, srv.kid)) {
        fputs("error: cannot derive public key\n", stderr);
        return 2;
    }
    snprintf(srv.issuer, sizeof(srv.issuer), "%s", issuer);
    snprintf(srv.admin_token, sizeof(srv.admin_token), "%s", admin_env);
    srv.ttl_teacher = 7 * 86400;
    srv.ttl_student = 30 * 86400;
    srv.ttl_access = 900;
    if (!access_ttl_text || !access_ttl_text[0]) access_ttl_text = getenv("FINEDU_ACCESS_TTL");
    if (access_ttl_text && access_ttl_text[0]) {
        char *end = NULL;
        long v = strtol(access_ttl_text, &end, 10);
        if (!end || *end != '\0' || v < 1 || v > 86400) {
            fputs("error: --access-ttl must be an integer between 1 and 86400\n", stderr);
            return 2;
        }
        srv.ttl_access = (int64_t)v;
    }

    if (!store_open(&srv.store, db_path, errbuf, sizeof(errbuf))) {
        fprintf(stderr, "error: %s\n", errbuf);
        return 2;
    }
    {
        int rc = server_run(&srv, host, port);
        store_close(&srv.store);
        return rc;
    }
}

int main(int argc, char **argv)
{
    /* Rebuild arguments as UTF-8 so non-ASCII paths and issuers work. */
    int wargc = 0;
    LPWSTR *wargv = CommandLineToArgvW(GetCommandLineW(), &wargc);
    char **args = NULL;
    int rc;
    if (!wargv) {
        fputs("error: cannot read command line\n", stderr);
        return 2;
    }
    args = (char **)xcalloc((size_t)wargc + 1, sizeof(char *));
    for (int i = 0; i < wargc; i++) args[i] = wide_to_utf8(wargv[i]);
    LocalFree(wargv);
    argc = wargc;
    argv = args;

    if (argc < 2) {
        print_usage(stderr);
        rc = 2;
        goto done;
    }
    if (strcmp(argv[1], "--help") == 0 || strcmp(argv[1], "-h") == 0 || strcmp(argv[1], "help") == 0) {
        print_usage(stdout);
        rc = 0;
        goto done;
    }
    if (strcmp(argv[1], "selftest") == 0) {
        rc = cmd_selftest();
        goto done;
    }
    if (strcmp(argv[1], "keygen") == 0) {
        const char *out = NULL;
        for (int i = 2; i < argc; i++) {
            if (strcmp(argv[i], "--out") == 0 && i + 1 < argc) {
                out = argv[++i];
            } else if (strncmp(argv[i], "--out=", 6) == 0) {
                out = argv[i] + 6;
            } else if (strcmp(argv[i], "--help") == 0 || strcmp(argv[i], "-h") == 0) {
                print_usage(stdout);
                rc = 0;
                goto done;
            } else {
                fprintf(stderr, "error: unknown argument: %s\n", argv[i]);
                rc = 2;
                goto done;
            }
        }
        if (!out || !out[0]) {
            fputs("error: --out is required\n", stderr);
            rc = 2;
            goto done;
        }
        rc = cmd_keygen(out);
        goto done;
    }
    if (strcmp(argv[1], "serve") == 0) {
        rc = cmd_serve(argc - 2, argv + 2);
        goto done;
    }
    fprintf(stderr, "error: unknown command: %s\n", argv[1]);
    rc = 2;
done:
    for (int i = 0; i < wargc; i++) free(args[i]);
    free(args);
    return rc;
}
