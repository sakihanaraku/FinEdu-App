#ifndef FINEDU_ED25519_H
#define FINEDU_ED25519_H

#include <stddef.h>

/* Initialize curve constants. Call once at startup before any other function. */
int ed25519_init(void);
int ed25519_public_key(const unsigned char seed[32], unsigned char public_key[32]);
int ed25519_sign(const unsigned char seed[32], const unsigned char *msg, size_t msg_len,
                 unsigned char signature[64]);
int ed25519_verify(const unsigned char public_key[32], const unsigned char *msg, size_t msg_len,
                   const unsigned char signature[64]);

#endif
