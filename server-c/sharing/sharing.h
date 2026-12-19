#ifndef FINEDU_SHARING_H
#define FINEDU_SHARING_H

#include "util.h"

enum { SH_OK = 0, SH_STORAGE = 1, SH_INVALID = 2, SH_CORRUPT = 3 };
enum { TICKET_OPEN = 0, TICKET_COMPLETED = 1, TICKET_FAILED = 2 };

typedef struct {
    char *id;
    char *space;
    char *owner;
    char *role;
    char *kind;
    char *title;
    size_t title_len;
    char *description;
    size_t description_len;
    char *file_name;
    uint64_t size;
    char *sha256;
    unsigned __int128 created_ns;
    char created_at[32];
} Resource;

typedef struct {
    char *upload_id;
    char *space;
    char *owner;
    char *role;
    char *token_digest;
    char *kind;
    char *title;
    size_t title_len;
    char *description;
    size_t description_len;
    char *file_name;
    uint64_t size;
    char *sha256;
    double expires_at;
    double created_at;
    int part_count;
    uint64_t received;
    int state;
    char *resource_id;
} UploadTicket;

/* Optional owner/role verifier used in external identity mode (unified server).
   Returns 1 when the owner and role can be trusted for stored metadata. */
typedef int (*SharingOwnerVerifier)(void *ctx, const char *owner, size_t owner_len,
                                    const char *role, const char *space);

typedef struct SharingService {
    wchar_t *root;
    wchar_t *resources_dir;
    wchar_t *tmp_dir;
    Resource **resources;
    size_t n_resources;
    size_t cap_resources;
    UploadTicket **uploads;
    size_t n_uploads;
    size_t cap_uploads;
    int ready;
    unsigned char cursor_key[32];
    unsigned __int128 last_ns;
    CRITICAL_SECTION lock;
    /* 0 = legacy local account rules (demo roles inferred from the login name);
       1 = external identity (role comes from the authority database, logins
       follow the authority login grammar and are verified by verify_owner). */
    int external_identity;
    SharingOwnerVerifier verify_owner;
    void *verify_owner_ctx;
    /* Capacity limits (0 means the built-in default). All counters are per
       space where a space is given. */
    uint64_t max_published_bytes;      /* total published bytes per space */
    uint64_t max_pending_bytes_total;  /* global pending upload bytes */
    uint64_t min_free_bytes;           /* disk headroom kept free */
} SharingService;

void sharing_init(SharingService *s, const wchar_t *storage_root);
void sharing_set_external_identity(SharingService *s, SharingOwnerVerifier verify, void *ctx);
void sharing_set_limits(SharingService *s, uint64_t max_published_bytes,
                        uint64_t max_pending_bytes, uint64_t min_free_bytes);
void sharing_destroy(SharingService *s);
void sharing_load(SharingService *s);

int sharing_ready(SharingService *s);
int sharing_live_locked(SharingService *s);
void sharing_cleanup_locked(SharingService *s, double now);
Resource *sharing_find_resource_locked(SharingService *s, const char *id);
UploadTicket *sharing_find_ticket_locked(SharingService *s, const char *upload_id);

int sharing_session_digest(const char *token, size_t len, char out_hex[65]);

int sharing_pending_quota_exceeded_locked(SharingService *s, const char *user, const char *space, uint64_t add_size);
int sharing_published_quota_exceeded_locked(SharingService *s, const char *space, uint64_t add_size);
int sharing_disk_space_low_locked(SharingService *s, uint64_t add_size);
int sharing_prepare_upload_locked(SharingService *s, const char *upload_id);
UploadTicket *sharing_add_ticket_locked(SharingService *s, const char *upload_id, const char *owner,
    const char *role, const char *space, const char *token_digest, const char *kind, const char *title, size_t title_len,
    const char *description, size_t description_len, const char *file_name, uint64_t size, const char *sha256);
int sharing_write_part_locked(SharingService *s, const char *upload_id, int index, const unsigned char *data, size_t len);
int sharing_read_part_locked(SharingService *s, const char *upload_id, int index, unsigned char **out, size_t *out_len);
int sharing_assemble_parts_locked(SharingService *s, UploadTicket *ticket, unsigned char **out, size_t *out_len);
void sharing_fail_upload_locked(SharingService *s, UploadTicket *ticket);
int sharing_publish_locked(SharingService *s, Resource *r, const unsigned char *data, size_t len);
Resource *sharing_make_resource(const char *id, const char *owner, const char *role, const char *space, const char *kind,
    const char *title, size_t title_len, const char *description, size_t description_len,
    const char *file_name, uint64_t size, const char *sha256, unsigned __int128 created_ns, const char *created_at);
void sharing_add_resource_locked(SharingService *s, Resource *r);
void sharing_free_resource(Resource *r);
int sharing_read_resource_locked(SharingService *s, Resource *r, unsigned char **out, size_t *out_len);
void sharing_forget_resource_locked(SharingService *s, Resource *r);
int sharing_withdraw_locked(SharingService *s, const char *resource_id);
void sharing_mark_completed_locked(SharingService *s, UploadTicket *ticket, const char *resource_id);
unsigned __int128 sharing_next_ns_locked(SharingService *s);
int sharing_list(SharingService *s, const char *user, const char *space, const char *kind, const char *q, size_t q_len,
    int mine, int limit, const char *cursor, size_t cursor_len, StrBuf *out_body, int *out_status);
int sharing_revoke_session(SharingService *s, const char *token, size_t len);

#endif
