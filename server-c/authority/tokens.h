#ifndef FINEDU_TOKENS_H
#define FINEDU_TOKENS_H

#include <stddef.h>
#include <stdint.h>

/* kid = base64url(sha256(public_key)[:8]) -> 11 chars + NUL */
int tokens_key_id(const unsigned char public_key[32], char out[16]);

int tokens_sign_binding(const unsigned char seed[32], const char issuer[65], const char kid[16],
                        const char *sub, const char *device, const char *role, int64_t iat,
                        char *out, size_t out_cap);

int tokens_sign_license(const unsigned char seed[32], const char issuer[65], const char kid[16],
                        const char *sub, const char *device, const char *role, int64_t iat,
                        int64_t nbf, int64_t exp, int64_t offline_until, int64_t epoch,
                        char *out, size_t out_cap);

/* Short-lived online access token (typ=finedu.access), used as the bearer
   credential for online APIs such as the sharing platform. */
int tokens_sign_access(const unsigned char seed[32], const char issuer[65], const char kid[16],
                       const char *sub, const char *device, const char *role, int64_t iat,
                       int64_t nbf, int64_t exp, int64_t epoch,
                       char *out, size_t out_cap);

#endif
