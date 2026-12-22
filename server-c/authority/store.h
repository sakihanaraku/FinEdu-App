#ifndef FINEDU_STORE_H
#define FINEDU_STORE_H

#include "util.h"

/* Result codes */
#define ST_OK 0
#define ST_ERR_AUTHORITY 1 /* generic validation error -> 422 */
#define ST_ERR_IDENTITY 2  /* duplicate login / unknown user or target -> 409/404 */
#define ST_ERR_ENROLL 3    /* enrollment rejected -> 403 */
#define ST_ERR_INTERNAL 4  /* database failure -> 500 */

/* Cloud database access layer. Same schema and behaviour as authority-py/service.py. */
typedef struct {
    void *db;          /* sqlite3* */
    HMODULE module;    /* sqlite3.dll */
    CRITICAL_SECTION lock;
} Store;

int store_open(Store *st, const char *db_path_utf8, char *errbuf, size_t errcap);
void store_close(Store *st);
int64_t store_epoch(Store *st);

typedef struct {
    char user_id[32];
    char login[300];
    size_t login_len;
    char role[16];
    char org[80];
} CreatedUser;

/* org selects the sharing space the user belongs to. NULL/empty means
   "default" (mapped to the legacy "local" space). */
int store_create_user(Store *st, const char *login, size_t login_len, const char *role,
                      size_t role_len, const char *org, size_t org_len, int64_t now,
                      CreatedUser *out);

typedef struct {
    char code[64];
    int64_t expires_at;
} CreatedEnrollment;

/* has_ttl == 0 uses the default 900 seconds. A non-integer ttl is reported by the caller. */
int store_create_enrollment(Store *st, const char *user_id, int has_ttl, int64_t ttl,
                            int64_t now, CreatedEnrollment *out);

typedef struct {
    char device_id[32];
    char user_id[32];
    char role[16];
    int64_t iat;
} Enrolled;

int store_enroll(Store *st, const char *code, size_t code_len, const char *secret,
                 size_t secret_len, const char *label, size_t label_len, int64_t now,
                 Enrolled *out);

typedef struct {
    char device_id[32];
    char user_id[32];
    char role[16];
    char org[80];
    int active;
    char reason[32];
} Identity;

int store_identify(Store *st, const char *device_id, const char *secret, Identity *out);

/* Looks up a device and its user for license verification (no secret needed;
   the caller has already verified the signed license). Returns 1 when the
   device exists and its user/role match the license claims; *out->active is
   then set together with the login name and a reason when inactive. */
typedef struct {
    char user_id[32];
    char login[300];
    char role[16];
    char org[80];
    int active;
    char reason[32];
} LicenseIdentity;

int store_license_identity(Store *st, const char *device_id, const char *user_id,
                           const char *role, LicenseIdentity *out);
int store_touch_device(Store *st, const char *device_id, int64_t now);
int store_revoke(Store *st, const char *target_type, size_t ttype_len, const char *target_id,
                 size_t tid_len, const char *reason, size_t reason_len, int64_t now,
                 int64_t *out_epoch);
int store_list_users(Store *st, int64_t now, Buf *out_json);

/* Admin token management. The database only keeps "v1:<salt hex>:<sha256 hex>";
   the plaintext token is never written to disk. */
int store_set_admin_token(Store *st, const char *token, size_t token_len, int64_t now,
                         const char *source);
/* Looks up the role of an existing user by login. Returns 1 when found. */
int store_login_role(Store *st, const char *login, char *role, size_t cap);
/* Looks up the role and organisation of an existing user by login. */
int store_login_identity(Store *st, const char *login, char *role, size_t role_cap,
                         char *org, size_t org_cap);
int store_get_admin_token_hash(Store *st, char *out, size_t cap);
int store_verify_admin_token(const char *stored, const char *token);

#endif
