#ifndef FINEDU_CRYPTO_H
#define FINEDU_CRYPTO_H

#include <stddef.h>

int crypto_global_init(void);
int sha256_buf(const void *data, size_t len, unsigned char out[32]);
int hmac_sha256(const void *key, size_t key_len, const void *data, size_t len, unsigned char out[32]);
int pbkdf2_hmac_sha256(const void *pwd, size_t pwd_len, const void *salt, size_t salt_len,
                       unsigned long long iterations, unsigned char out[32]);
void random_bytes(void *buf, size_t n);
void hex_lower(const unsigned char *in, size_t n, char *out); /* out needs 2n+1 */
int dpapi_unprotect(const unsigned char *in, size_t in_len, unsigned char **out, size_t *out_len);
char *base64url_encode(const unsigned char *data, size_t len);
int base64url_decode(const char *s, size_t len, unsigned char **out, size_t *out_len);

#endif
