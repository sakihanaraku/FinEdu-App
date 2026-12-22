#ifndef FINEDU_UNI_AUTHORITY_GLUE_H
#define FINEDU_UNI_AUTHORITY_GLUE_H

#include <stddef.h>
#include <stdint.h>

/* Thin bridge between the unified server and the authority modules (server-c/authority/). It only
   exposes plain C types so it can be included next to the sharing headers. */

typedef struct UniAuthority UniAuthority;

/* Admin token sources reported by uni_authority_start. */
enum {
    UNI_ADMIN_DB = 0,          /* existing hash in the database is used */
    UNI_ADMIN_ENV_INIT = 1,    /* database had none: initialized from admin_token */
    UNI_ADMIN_AUTO_INIT = 2,   /* database had none: random token generated and returned */
    UNI_ADMIN_ENV_IGNORED = 3  /* database already has a hash: admin_token ignored */
};

/* The database hash is the single source of truth for admin auth. admin_token
   (from the environment) is only used to initialize an empty database; when a
   hash already exists it never overrides or revives it. A random token is
   generated (returned via *generated_token_out, malloc'd) when the database has
   no hash and no admin_token is given. *admin_source_out receives one of the
   UNI_ADMIN_* values. */
UniAuthority *uni_authority_start(const char *db_path, const char *key_path,
                                  const char *issuer, const char *admin_token,
                                  char **generated_token_out, int *admin_source_out,
                                  char *errbuf, size_t errcap);
void uni_authority_stop(UniAuthority *a);

/* Serve one HTTP request on a connected socket (passed as SOCKET) and close it. */
int uni_authority_handle_socket(UniAuthority *a, void *sock_handle);

/* Verify an Ed25519 license token issued by this server and check the current
   device/user state (revocation) in the database. Returns 1 on success and sets
   *login_out (malloc'd UTF-8 login) and *role_out (static "teacher"/"student"). */
int uni_authority_verify_license(UniAuthority *a, const char *token, size_t token_len,
                                 char **login_out, const char **role_out);

/* Verify a short-lived online access token (typ=finedu.access) issued by
   /v1/device/authorize. The long-lived offline license is NOT accepted here.
   Re-checks the device/user state in the database on every request. On success
   returns the login, role and the sharing space derived from the user's org. */
int uni_authority_verify_access(UniAuthority *a, const char *token, size_t token_len,
                                char **login_out, const char **role_out, char **space_out);

/* Override the short-lived online window (seconds); default 900. */
void uni_authority_set_access_ttl(UniAuthority *a, int64_t seconds);

/* Writes a new signing key file (never overwrites); prints {"publicKey","keyId"}
   to stdout. Returns 1 on success. */
int uni_authority_keygen(const char *out_path, char *errbuf, size_t errcap);

/* Store/rotate the admin token hash in the database (generating a random token
   when explicit_token is NULL/empty). Returns the token via *out_token. */
int uni_authority_set_admin_token(const char *db_path, const char *explicit_token,
                                  char **out_token, char *errbuf, size_t errcap);

/* Looks up the database role of a login (owner verification for stored
   sharing metadata). Returns 1 when the user exists and copies its role. */
int uni_authority_login_role(UniAuthority *a, const char *login, size_t login_len,
                             char *role, size_t role_cap);

/* Looks up role and sharing space (derived from org) for an existing login. */
int uni_authority_login_identity(UniAuthority *a, const char *login, size_t login_len,
                                 char *role, size_t role_cap, char *space, size_t space_cap);

const char *uni_authority_issuer(const UniAuthority *a);
const char *uni_authority_kid(const UniAuthority *a);

#endif
