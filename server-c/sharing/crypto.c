#include "crypto.h"
#include "util.h"

#include <windows.h>
#include <dpapi.h>
#include <bcrypt.h>
#include <stdio.h>
#include <string.h>
#include <stdlib.h>

#ifndef NT_SUCCESS
#define NT_SUCCESS(Status) (((NTSTATUS)(Status)) >= 0)
#endif

int crypto_global_init(void) { return 1; }

static int sha256_ctx(const void *data, size_t len, unsigned char out[32]) {
    BCRYPT_ALG_HANDLE alg = NULL;
    BCRYPT_HASH_HANDLE hash = NULL;
    PUCHAR obj = NULL;
    int ok = 0;
    if (!NT_SUCCESS(BCryptOpenAlgorithmProvider(&alg, BCRYPT_SHA256_ALGORITHM, NULL, 0))) goto done;
    DWORD obj_len = 0, got = 0;
    if (!NT_SUCCESS(BCryptGetProperty(alg, BCRYPT_OBJECT_LENGTH, (PUCHAR)&obj_len, sizeof(obj_len), &got, 0))) goto done;
    obj = xmalloc(obj_len ? obj_len : 1);
    if (!NT_SUCCESS(BCryptCreateHash(alg, &hash, obj, obj_len, NULL, 0, 0))) goto done;
    size_t off = 0;
    while (off < len) {
        ULONG chunk = (ULONG)((len - off) > 0x40000000U ? 0x40000000U : (len - off));
        if (!NT_SUCCESS(BCryptHashData(hash, (PUCHAR)((const unsigned char *)data + off), chunk, 0))) goto done;
        off += chunk;
    }
    if (!NT_SUCCESS(BCryptFinishHash(hash, out, 32, 0))) goto done;
    ok = 1;
done:
    if (hash) BCryptDestroyHash(hash);
    if (alg) BCryptCloseAlgorithmProvider(alg, 0);
    free(obj);
    return ok;
}
int sha256_buf(const void *data, size_t len, unsigned char out[32]) {
    return sha256_ctx(data, len, out);
}
int hmac_sha256(const void *key, size_t key_len, const void *data, size_t len, unsigned char out[32]) {
    BCRYPT_ALG_HANDLE alg = NULL;
    BCRYPT_HASH_HANDLE hash = NULL;
    PUCHAR obj = NULL;
    int ok = 0;
    if (!NT_SUCCESS(BCryptOpenAlgorithmProvider(&alg, BCRYPT_SHA256_ALGORITHM, NULL, BCRYPT_ALG_HANDLE_HMAC_FLAG))) goto done;
    DWORD obj_len = 0, got = 0;
    if (!NT_SUCCESS(BCryptGetProperty(alg, BCRYPT_OBJECT_LENGTH, (PUCHAR)&obj_len, sizeof(obj_len), &got, 0))) goto done;
    obj = xmalloc(obj_len ? obj_len : 1);
    if (!NT_SUCCESS(BCryptCreateHash(alg, &hash, obj, obj_len, (PUCHAR)key, (ULONG)key_len, 0))) goto done;
    if (len > 0 && !NT_SUCCESS(BCryptHashData(hash, (PUCHAR)data, (ULONG)len, 0))) goto done;
    if (!NT_SUCCESS(BCryptFinishHash(hash, out, 32, 0))) goto done;
    ok = 1;
done:
    if (hash) BCryptDestroyHash(hash);
    if (alg) BCryptCloseAlgorithmProvider(alg, 0);
    free(obj);
    return ok;
}
int pbkdf2_hmac_sha256(const void *pwd, size_t pwd_len, const void *salt, size_t salt_len,
                       unsigned long long iterations, unsigned char out[32]) {
    BCRYPT_ALG_HANDLE alg = NULL;
    int ok = 0;
    if (!NT_SUCCESS(BCryptOpenAlgorithmProvider(&alg, BCRYPT_SHA256_ALGORITHM, NULL, BCRYPT_ALG_HANDLE_HMAC_FLAG))) goto done;
    NTSTATUS st = BCryptDeriveKeyPBKDF2(alg, (PUCHAR)pwd, (ULONG)pwd_len, (PUCHAR)salt, (ULONG)salt_len,
                                        iterations, out, 32, 0);
    if (NT_SUCCESS(st)) ok = 1;
done:
    if (alg) BCryptCloseAlgorithmProvider(alg, 0);
    return ok;
}
void random_bytes(void *buf, size_t n) {
    unsigned char *p = (unsigned char *)buf;
    while (n > 0) {
        ULONG chunk = (ULONG)(n > 0x40000000U ? 0x40000000U : n);
        if (!NT_SUCCESS(BCryptGenRandom(NULL, p, chunk, BCRYPT_USE_SYSTEM_PREFERRED_RNG))) {
            /* Extremely unlikely; fall back to process/entropy mixed value would be unsafe, abort. */
            fputs("error: random number generator failed\n", stderr);
            exit(1);
        }
        p += chunk;
        n -= chunk;
    }
}
void hex_lower(const unsigned char *in, size_t n, char *out) {
    static const char hex[] = "0123456789abcdef";
    for (size_t i = 0; i < n; i++) {
        out[i * 2] = hex[(in[i] >> 4) & 0xF];
        out[i * 2 + 1] = hex[in[i] & 0xF];
    }
    out[n * 2] = 0;
}
int dpapi_unprotect(const unsigned char *in, size_t in_len, unsigned char **out, size_t *out_len) {
    if (in_len > 0xFFFFFFFFU) return 0;
    DATA_BLOB src;
    src.cbData = (DWORD)in_len;
    src.pbData = (BYTE *)in;
    DATA_BLOB dst;
    dst.cbData = 0;
    dst.pbData = NULL;
    if (!CryptUnprotectData(&src, NULL, NULL, NULL, NULL, CRYPTPROTECT_UI_FORBIDDEN, &dst)) return 0;
    unsigned char *copy = xmalloc((size_t)dst.cbData + 1);
    if (dst.cbData > 0 && dst.pbData) memcpy(copy, dst.pbData, dst.cbData);
    copy[dst.cbData] = 0;
    if (dst.pbData) {
        SecureZeroMemory(dst.pbData, dst.cbData);
        LocalFree(dst.pbData);
    }
    *out = copy;
    *out_len = (size_t)dst.cbData;
    return 1;
}
static const char B64U[] = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";
char *base64url_encode(const unsigned char *data, size_t len) {
    size_t olen = (len / 3) * 4 + (len % 3 == 1 ? 2 : (len % 3 == 2 ? 3 : 0));
    char *out = xmalloc(olen + 1);
    size_t i = 0, o = 0;
    while (i + 3 <= len) {
        uint32_t v = ((uint32_t)data[i] << 16) | ((uint32_t)data[i + 1] << 8) | data[i + 2];
        out[o++] = B64U[(v >> 18) & 0x3F];
        out[o++] = B64U[(v >> 12) & 0x3F];
        out[o++] = B64U[(v >> 6) & 0x3F];
        out[o++] = B64U[v & 0x3F];
        i += 3;
    }
    if (i + 1 == len) {
        uint32_t v = ((uint32_t)data[i] << 16);
        out[o++] = B64U[(v >> 18) & 0x3F];
        out[o++] = B64U[(v >> 12) & 0x3F];
    } else if (i + 2 == len) {
        uint32_t v = ((uint32_t)data[i] << 16) | ((uint32_t)data[i + 1] << 8);
        out[o++] = B64U[(v >> 18) & 0x3F];
        out[o++] = B64U[(v >> 12) & 0x3F];
        out[o++] = B64U[(v >> 6) & 0x3F];
    }
    out[o] = 0;
    return out;
}
static int b64u_val(unsigned char c) {
    if (c >= 'A' && c <= 'Z') return c - 'A';
    if (c >= 'a' && c <= 'z') return c - 'a' + 26;
    if (c >= '0' && c <= '9') return c - '0' + 52;
    if (c == '-') return 62;
    if (c == '_') return 63;
    return -1;
}
int base64url_decode(const char *s, size_t len, unsigned char **out, size_t *out_len) {
    if (len == 0 || len % 4 == 1) return 0;
    for (size_t i = 0; i < len; i++) if (b64u_val((unsigned char)s[i]) < 0) return 0;
    size_t ocap = (len / 4) * 3 + 3;
    unsigned char *buf = xmalloc(ocap + 1);
    size_t o = 0, i = 0;
    while (i < len) {
        size_t rem = len - i;
        int a = b64u_val((unsigned char)s[i]);
        int b = rem > 1 ? b64u_val((unsigned char)s[i + 1]) : -1;
        int c = rem > 2 ? b64u_val((unsigned char)s[i + 2]) : -1;
        int d = rem > 3 ? b64u_val((unsigned char)s[i + 3]) : -1;
        if (a < 0 || b < 0) { free(buf); return 0; }
        buf[o++] = (unsigned char)((a << 2) | (b >> 4));
        if (c >= 0) {
            buf[o++] = (unsigned char)(((b & 0xF) << 4) | (c >> 2));
            if (d >= 0) buf[o++] = (unsigned char)(((c & 0x3) << 6) | d);
        } else if (rem != 2) { free(buf); return 0; }
        i += rem >= 4 ? 4 : rem;
    }
    buf[o] = 0;
    *out = buf;
    *out_len = o;
    return 1;
}
