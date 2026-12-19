#ifndef FINEDU_ACCOUNTS_H
#define FINEDU_ACCOUNTS_H

#include "util.h"

typedef struct Auth Auth;

enum {
    LOGIN_OK = 0,
    LOGIN_INVALID = 1,
    LOGIN_LOCKED = 2,
    LOGIN_UNAVAILABLE = 3
};

Auth *auth_create(const wchar_t *db_path);
void auth_destroy(Auth *a);
void auth_load(Auth *a);
int auth_verify_token(Auth *a, const char *token, size_t len);
char *auth_username_for_token(Auth *a, const char *token, size_t len); /* malloc'd or NULL */
void auth_logout_token(Auth *a, const char *token, size_t len);
void auth_state_json(Auth *a, const char *bearer, size_t bearer_len, StrBuf *out);
int auth_login(Auth *a, const char *username, size_t username_len,
               const unsigned char *pwd, size_t pwd_len, char **out_token,
               unsigned char out_salt[16]);

#endif
