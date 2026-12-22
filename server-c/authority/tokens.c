/* Canonical signed tokens (same wire format as authority_py/tokens.py). */
#include "tokens.h"
#include "ed25519.h"
#include "util.h"

int tokens_key_id(const unsigned char public_key[32], char out[16])
{
    unsigned char digest[32];
    if (!sha256_parts(public_key, 32, NULL, 0, NULL, 0, digest)) return 0;
    b64url_encode(digest, 8, out);
    return 1;
}

static int finish_token(const unsigned char seed[32], const Buf *canonical, char *out, size_t out_cap)
{
    size_t body_len = b64url_len(canonical->len);
    size_t sig_len = b64url_len(64);
    if (body_len + 1 + sig_len + 1 > out_cap) return 0;
    b64url_encode((const unsigned char *)(canonical->data ? canonical->data : ""), canonical->len, out);
    unsigned char sig[64];
    if (!ed25519_sign(seed, (const unsigned char *)out, body_len, sig)) return 0;
    out[body_len] = '.';
    b64url_encode(sig, 64, out + body_len + 1);
    return 1;
}

int tokens_sign_binding(const unsigned char seed[32], const char issuer[65], const char kid[16],
                        const char *sub, const char *device, const char *role, int64_t iat,
                        char *out, size_t out_cap)
{
    Buf b;
    int ok;
    char jti[32];
    unsigned char rnd[12];
    random_bytes(rnd, sizeof(rnd));
    hex_lower(rnd, sizeof(rnd), jti);
    buf_init(&b);
    /* keys sorted: device, iat, iss, jti, kid, role, sub, typ, v */
    buf_puts(&b, "{\"device\":");
    buf_json_str(&b, device, strlen(device));
    buf_puts(&b, ",\"iat\":");
    buf_i64(&b, iat);
    buf_puts(&b, ",\"iss\":");
    buf_json_str(&b, issuer, strlen(issuer));
    buf_puts(&b, ",\"jti\":");
    buf_json_str(&b, jti, strlen(jti));
    buf_puts(&b, ",\"kid\":");
    buf_json_str(&b, kid, strlen(kid));
    buf_puts(&b, ",\"role\":");
    buf_json_str(&b, role, strlen(role));
    buf_puts(&b, ",\"sub\":");
    buf_json_str(&b, sub, strlen(sub));
    buf_puts(&b, ",\"typ\":\"finedu.binding\",\"v\":1}");
    ok = finish_token(seed, &b, out, out_cap);
    buf_free(&b);
    return ok;
}

int tokens_sign_license(const unsigned char seed[32], const char issuer[65], const char kid[16],
                        const char *sub, const char *device, const char *role, int64_t iat,
                        int64_t nbf, int64_t exp, int64_t offline_until, int64_t epoch,
                        char *out, size_t out_cap)
{
    Buf b;
    int ok;
    char jti[32];
    unsigned char rnd[12];
    random_bytes(rnd, sizeof(rnd));
    hex_lower(rnd, sizeof(rnd), jti);
    buf_init(&b);
    /* keys sorted: device, epoch, exp, iat, iss, jti, kid, nbf, offlineUntil, role, sub, typ, v */
    buf_puts(&b, "{\"device\":");
    buf_json_str(&b, device, strlen(device));
    buf_puts(&b, ",\"epoch\":");
    buf_i64(&b, epoch);
    buf_puts(&b, ",\"exp\":");
    buf_i64(&b, exp);
    buf_puts(&b, ",\"iat\":");
    buf_i64(&b, iat);
    buf_puts(&b, ",\"iss\":");
    buf_json_str(&b, issuer, strlen(issuer));
    buf_puts(&b, ",\"jti\":");
    buf_json_str(&b, jti, strlen(jti));
    buf_puts(&b, ",\"kid\":");
    buf_json_str(&b, kid, strlen(kid));
    buf_puts(&b, ",\"nbf\":");
    buf_i64(&b, nbf);
    buf_puts(&b, ",\"offlineUntil\":");
    buf_i64(&b, offline_until);
    buf_puts(&b, ",\"role\":");
    buf_json_str(&b, role, strlen(role));
    buf_puts(&b, ",\"sub\":");
    buf_json_str(&b, sub, strlen(sub));
    buf_puts(&b, ",\"typ\":\"finedu.license\",\"v\":1}");
    ok = finish_token(seed, &b, out, out_cap);
    buf_free(&b);
    return ok;
}

int tokens_sign_access(const unsigned char seed[32], const char issuer[65], const char kid[16],
                       const char *sub, const char *device, const char *role, int64_t iat,
                       int64_t nbf, int64_t exp, int64_t epoch,
                       char *out, size_t out_cap)
{
    Buf b;
    int ok;
    char jti[32];
    unsigned char rnd[12];
    random_bytes(rnd, sizeof(rnd));
    hex_lower(rnd, sizeof(rnd), jti);
    buf_init(&b);
    /* keys sorted: device, epoch, exp, iat, iss, jti, kid, nbf, role, sub, typ, v */
    buf_puts(&b, "{\"device\":");
    buf_json_str(&b, device, strlen(device));
    buf_puts(&b, ",\"epoch\":");
    buf_i64(&b, epoch);
    buf_puts(&b, ",\"exp\":");
    buf_i64(&b, exp);
    buf_puts(&b, ",\"iat\":");
    buf_i64(&b, iat);
    buf_puts(&b, ",\"iss\":");
    buf_json_str(&b, issuer, strlen(issuer));
    buf_puts(&b, ",\"jti\":");
    buf_json_str(&b, jti, strlen(jti));
    buf_puts(&b, ",\"kid\":");
    buf_json_str(&b, kid, strlen(kid));
    buf_puts(&b, ",\"nbf\":");
    buf_i64(&b, nbf);
    buf_puts(&b, ",\"role\":");
    buf_json_str(&b, role, strlen(role));
    buf_puts(&b, ",\"sub\":");
    buf_json_str(&b, sub, strlen(sub));
    buf_puts(&b, ",\"typ\":\"finedu.access\",\"v\":1}");
    ok = finish_token(seed, &b, out, out_cap);
    buf_free(&b);
    return ok;
}
