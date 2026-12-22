#include "sharing.h"
#include "crypto.h"
#include "json.h"

#include <stdlib.h>
#include <string.h>
#include <stdio.h>

#define MAX_FILE_BYTES 20971520ULL
#define PART_SIZE 192000ULL
#define MAX_RESPONSE_BYTES (256U * 1024U)
#define MAX_META_BYTES (64U * 1024U)
#define MAX_LIST_LIMIT 100
#define TICKET_TTL 1800.0
#define MAX_PENDING_UPLOADS 32
#define MAX_PENDING_BYTES (128ULL * 1024ULL * 1024ULL)
#define MAX_PENDING_UPLOADS_TOTAL 256
#define DEFAULT_MAX_PENDING_BYTES_TOTAL (512ULL * 1024ULL * 1024ULL)
#define DEFAULT_MAX_PUBLISHED_BYTES (2ULL * 1024ULL * 1024ULL * 1024ULL)
#define DEFAULT_MIN_FREE_BYTES (64ULL * 1024ULL * 1024ULL)
#define MAX_CURSOR_LENGTH 512
#define RESOURCE_VERSION 1
#define LOCAL_SPACE "local"

enum { LOAD_OK = 0, LOAD_CORRUPT = 1, LOAD_UNREADABLE = 2, LOAD_UNVERIFIABLE = 3 };

/* ---------- small helpers ---------- */
static void *arr_push(void **arr, size_t *n, size_t *cap, size_t elem) {
    if (*n == *cap) {
        *cap = *cap ? *cap * 2 : 8;
        *arr = xrealloc(*arr, (*cap) * elem);
    }
    void *slot = (char *)(*arr) + (*n) * elem;
    (*n)++;
    return slot;
}

static void free_resource(Resource *r) {
    if (!r) return;
    free(r->id); free(r->space); free(r->owner); free(r->role); free(r->kind);
    free(r->title); free(r->description); free(r->file_name); free(r->sha256);
    free(r);
}
void sharing_free_resource(Resource *r) { free_resource(r); }
static void free_ticket_fields(UploadTicket *t) {
    free(t->upload_id); free(t->space); free(t->owner); free(t->role); free(t->token_digest);
    free(t->kind); free(t->title); free(t->description); free(t->file_name); free(t->sha256);
    free(t->resource_id);
}
static void free_ticket(UploadTicket *t) {
    if (!t) return;
    free_ticket_fields(t);
    free(t);
}

Resource *sharing_make_resource(const char *id, const char *owner, const char *role, const char *space, const char *kind,
    const char *title, size_t title_len, const char *description, size_t description_len,
    const char *file_name, uint64_t size, const char *sha256, unsigned __int128 created_ns, const char *created_at) {
    Resource *r = xcalloc(1, sizeof(Resource));
    r->id = xstrdup(id);
    r->space = xstrdup(space && space[0] ? space : LOCAL_SPACE);
    r->owner = xstrdup(owner);
    r->role = xstrdup(role);
    r->kind = xstrdup(kind);
    r->title = xstrndup(title, title_len);
    r->title_len = title_len;
    r->description = xstrndup(description, description_len);
    r->description_len = description_len;
    r->file_name = xstrdup(file_name);
    r->size = size;
    r->sha256 = xstrdup(sha256);
    r->created_ns = created_ns;
    {
        size_t cl = strlen(created_at);
        if (cl > sizeof(r->created_at) - 1) cl = sizeof(r->created_at) - 1;
        memcpy(r->created_at, created_at, cl);
        r->created_at[cl] = 0;
    }
    return r;
}

/* ---------- path safety ---------- */
static int roots_safe(SharingService *s) {
    if (path_is_link(s->root) || path_is_link(s->resources_dir) || path_is_link(s->tmp_dir)) return 0;
    wchar_t *root_real = NULL;
    if (!realpath_win(s->root, &root_real)) return 0;
    int ok = 1;
    const wchar_t *dirs[3] = { s->root, s->resources_dir, s->tmp_dir };
    for (int i = 0; i < 3 && ok; i++) {
        if (!resolves_inside_path(root_real, dirs[i])) ok = 0;
    }
    free(root_real);
    return ok;
}
int sharing_live_locked(SharingService *s) {
    return s->ready && roots_safe(s);
}
static int safe_resource_path(SharingService *s, const char *name, wchar_t **out) {
    if (!roots_safe(s)) return 0;
    wchar_t *wname = utf8_to_wide(name);
    if (!wname) return 0;
    wchar_t *path = wcs_join(s->resources_dir, wname);
    free(wname);
    if (path_is_link(path)) { free(path); return 0; }
    wchar_t *res_real = NULL;
    if (!realpath_win(s->resources_dir, &res_real)) { free(path); return 0; }
    int ok = resolves_inside_path(res_real, path);
    free(res_real);
    if (!ok) { free(path); return 0; }
    *out = path;
    return 1;
}
static int safe_upload_dir(SharingService *s, const char *upload_id, wchar_t **out) {
    if (!roots_safe(s)) return 0;
    wchar_t *wname = utf8_to_wide(upload_id);
    if (!wname) return 0;
    wchar_t *path = wcs_join(s->tmp_dir, wname);
    free(wname);
    if (path_is_link(path)) { free(path); return 0; }
    wchar_t *tmp_real = NULL;
    if (!realpath_win(s->tmp_dir, &tmp_real)) { free(path); return 0; }
    int ok = resolves_inside_path(tmp_real, path);
    free(tmp_real);
    if (!ok) { free(path); return 0; }
    *out = path;
    return 1;
}
static int safe_part_path(SharingService *s, const char *upload_id, int index, wchar_t **out) {
    wchar_t *udir = NULL;
    if (!safe_upload_dir(s, upload_id, &udir)) return 0;
    char nm[32];
    snprintf(nm, sizeof(nm), "part-%d", index);
    wchar_t *wnm = utf8_to_wide(nm);
    if (!wnm) { free(udir); return 0; }
    wchar_t *path = wcs_join(udir, wnm);
    free(wnm);
    if (path_is_link(path)) { free(path); free(udir); return 0; }
    wchar_t *u_real = NULL;
    if (!realpath_win(udir, &u_real)) { free(path); free(udir); return 0; }
    int ok = resolves_inside_path(u_real, path);
    free(u_real);
    free(udir);
    if (!ok) { free(path); return 0; }
    *out = path;
    return 1;
}

/* ---------- stored metadata validation ---------- */
static const char *RESOURCE_KEYS[] = {
    "v", "id", "space", "owner", "role", "kind", "title", "description",
    "fileName", "size", "sha256", "createdNs", "createdAt"
};
static int json_str_eq_lit(const JsonValue *v, const char *lit) {
    if (!v || v->type != JSON_STRING) return 0;
    size_t n = strlen(lit);
    return v->slen == n && memcmp(v->str, lit, n) == 0;
}
static int json_uint_eq(const JsonValue *v, uint64_t want) {
    if (!v || v->type != JSON_INT || !v->fits) return 0;
    if (v->neg && v->mag != 0) return 0;
    return v->mag == (unsigned __int128)want;
}
static int json_is_nonneg_int(const JsonValue *v) {
    if (!v || v->type != JSON_INT || !v->fits) return 0;
    if (v->neg && v->mag != 0) return 0;
    return 1;
}
/* Sharing space name: [A-Za-z0-9][A-Za-z0-9._-]{0,79}. "local" is the default
   organisation's space; other organisations get "org-<id>". */
static int space_valid_n(const char *s, size_t len) {
    if (!s || len < 1 || len > 80) return 0;
    for (size_t i = 0; i < len; i++) {
        unsigned char c = (unsigned char)s[i];
        int alpha = (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9');
        if (i == 0) {
            if (!alpha) return 0;
        } else if (!alpha && c != '.' && c != '_' && c != '-') {
            return 0;
        }
    }
    return 1;
}

/* Authority login grammar: after trimming no whitespace, 1-64 code points, no
   control characters (including DEL), valid UTF-8. In external identity mode a
   stored owner failing this rule is "unverifiable" (kept on disk, not served)
   rather than corrupt, so legacy or foreign data is never deleted at startup. */
static int external_owner_syntax_ok(const char *s, size_t len) {
    size_t st = 0, en = 0, count = 0;
    if (len == 0 || !utf8_valid_n((const unsigned char *)s, len)) return 0;
    py_strip_range(s, len, &st, &en);
    if (st != 0 || en != len) return 0;
    for (size_t i = 0; i < len; i++) {
        unsigned char c = (unsigned char)s[i];
        if (c < 0x20 || c == 0x7f) return 0;
        if ((c & 0xC0) != 0x80) count++;
    }
    return count >= 1 && count <= 64;
}

static int resource_from_stored(const JsonValue *payload, const char *expected_id, SharingService *s,
                                Resource **out, int *unverifiable) {
    if (unverifiable) *unverifiable = 0;
    if (!json_object_has_exact_keys(payload, RESOURCE_KEYS, 13)) return 0;
    if (!json_uint_eq(json_object_get(payload, "v"), RESOURCE_VERSION)) return 0;
    const JsonValue *id = json_object_get(payload, "id");
    size_t eid_len = strlen(expected_id);
    if (!id || id->type != JSON_STRING || id->slen != eid_len || memcmp(id->str, expected_id, eid_len) != 0) return 0;
    if (!id_pattern_ok_n(id->str, id->slen)) return 0;
    const JsonValue *space = json_object_get(payload, "space");
    if (!space || space->type != JSON_STRING || !space_valid_n(space->str, space->slen)) return 0;
    if (space->slen >= 96) return 0;
    char space_name[96];
    memcpy(space_name, space->str, space->slen);
    space_name[space->slen] = '\0';
    if (!s->external_identity && strcmp(space_name, LOCAL_SPACE) != 0) return 0;
    const JsonValue *owner = json_object_get(payload, "owner");
    const JsonValue *role = json_object_get(payload, "role");
    if (!owner || owner->type != JSON_STRING || !role || role->type != JSON_STRING) return 0;
    const JsonValue *kind = json_object_get(payload, "kind");
    if (!json_str_eq_lit(kind, "document") && !json_str_eq_lit(kind, "skill")) return 0;
    const char *kind_lit = kind->slen == 8 ? "document" : "skill";
    const JsonValue *title = json_object_get(payload, "title");
    if (!title || title->type != JSON_STRING) return 0;
    {
        size_t st = 0, en = 0;
        py_strip_range(title->str, title->slen, &st, &en);
        if (st != 0 || en != title->slen) return 0;
        size_t units = utf8_units_n(title->str, title->slen);
        if (units < 1 || units > 80) return 0;
    }
    const JsonValue *desc = json_object_get(payload, "description");
    if (!desc || desc->type != JSON_STRING) return 0;
    {
        size_t units = utf8_units_n(desc->str, desc->slen);
        if (units > 500) return 0;
    }
    const JsonValue *fname = json_object_get(payload, "fileName");
    if (!fname || fname->type != JSON_STRING) return 0;
    if (!valid_file_name_n(fname->str, fname->slen)) return 0;
    if (!kind_extension_ok_n(kind_lit, fname->str, fname->slen)) return 0;
    const JsonValue *size = json_object_get(payload, "size");
    if (!json_is_nonneg_int(size) || size->mag < 1 || size->mag > MAX_FILE_BYTES) return 0;
    const JsonValue *sha = json_object_get(payload, "sha256");
    if (!sha || sha->type != JSON_STRING || !is_sha256_hex_n(sha->str, sha->slen, 1)) return 0;
    const JsonValue *cns = json_object_get(payload, "createdNs");
    if (!cns || cns->type != JSON_INT || !cns->fits || (cns->neg && cns->mag != 0)) return 0;
    if (cns->mag <= 0 || cns->mag > FINEDU_MAX_SORTABLE_NS) return 0;
    unsigned __int128 created_ns = cns->mag;
    char formatted[32];
    if (!format_time_ns(created_ns, formatted)) return 0;
    const JsonValue *cat = json_object_get(payload, "createdAt");
    if (!cat || cat->type != JSON_STRING) return 0;
    size_t flen = strlen(formatted);
    if (cat->slen != flen || memcmp(cat->str, formatted, flen) != 0) return 0;
    if (!s->external_identity) {
        const char *expect_role = role_for_username_n(owner->str, owner->slen);
        if (!expect_role) return 0;
        if (!json_str_eq_lit(role, expect_role)) return 0;
    } else {
        int role_ok = json_str_eq_lit(role, "teacher") || json_str_eq_lit(role, "student");
        if (!external_owner_syntax_ok(owner->str, owner->slen) || !role_ok) {
            if (unverifiable) *unverifiable = 1;
            return 0;
        }
        if (s->verify_owner && !s->verify_owner(s->verify_owner_ctx, owner->str, owner->slen, role->str, space_name)) {
            if (unverifiable) *unverifiable = 1;
            return 0;
        }
    }
    Resource *r = xcalloc(1, sizeof(Resource));
    r->id = xstrndup(id->str, id->slen);
    r->space = xstrdup(space_name);
    r->owner = xstrndup(owner->str, owner->slen);
    r->role = xstrndup(role->str, role->slen);
    r->kind = xstrdup(kind_lit);
    r->title = xstrndup(title->str, title->slen);
    r->title_len = title->slen;
    r->description = xstrndup(desc->str, desc->slen);
    r->description_len = desc->slen;
    r->file_name = xstrndup(fname->str, fname->slen);
    r->size = (uint64_t)size->mag;
    r->sha256 = xstrndup(sha->str, sha->slen);
    r->created_ns = created_ns;
    {
        size_t cl = strlen(formatted);
        if (cl > sizeof(r->created_at) - 1) cl = sizeof(r->created_at) - 1;
        memcpy(r->created_at, formatted, cl);
        r->created_at[cl] = 0;
    }
    *out = r;
    return 1;
}

/* ---------- startup scan ---------- */
static int load_one(SharingService *s, const char *stem, const wchar_t *meta_path,
                    const wchar_t *blob_path, Resource **out) {
    if (!meta_path || !blob_path) return LOAD_CORRUPT;
    WIN32_FIND_DATAW fd;
    int lr = lstat_fd(meta_path, &fd);
    if (lr != 1) return LOAD_UNREADABLE;
    uint64_t msize = ((uint64_t)fd.nFileSizeHigh << 32) | (uint64_t)fd.nFileSizeLow;
    if (msize > MAX_META_BYTES) return LOAD_CORRUPT;
    unsigned char *raw = NULL;
    size_t raw_len = 0;
    int rr = path_read_file(meta_path, &raw, &raw_len);
    if (rr != 0) return LOAD_UNREADABLE;
    JsonValue *payload = json_parse((const char *)raw, raw_len);
    free(raw);
    if (!payload) return LOAD_CORRUPT;
    Resource *res = NULL;
    int unverifiable = 0;
    int ok = resource_from_stored(payload, stem, s, &res, &unverifiable);
    json_free(payload);
    if (!ok) return unverifiable ? LOAD_UNVERIFIABLE : LOAD_CORRUPT;
    WIN32_FIND_DATAW bfd;
    int br = lstat_fd(blob_path, &bfd);
    if (br != 1) { free_resource(res); return LOAD_UNREADABLE; }
    uint64_t bsize = ((uint64_t)bfd.nFileSizeHigh << 32) | (uint64_t)bfd.nFileSizeLow;
    if (bsize != res->size) { free_resource(res); return LOAD_CORRUPT; }
    unsigned char *data = NULL;
    size_t data_len = 0;
    rr = path_read_file(blob_path, &data, &data_len);
    if (rr != 0) { free_resource(res); return LOAD_UNREADABLE; }
    if (data_len != res->size) { free(data); free_resource(res); return LOAD_CORRUPT; }
    unsigned char digest[32];
    char hex[65];
    if (!sha256_buf(data, data_len, digest)) { free(data); free_resource(res); return LOAD_UNREADABLE; }
    free(data);
    hex_lower(digest, 32, hex);
    if (strcmp(hex, res->sha256) != 0) { free_resource(res); return LOAD_CORRUPT; }
    *out = res;
    return LOAD_OK;
}
typedef struct {
    char *stem;
    wchar_t *json_path;
    wchar_t *bin_path;
} Candidate;

static int scan_resources(SharingService *s) {
    wchar_t *pat = wcs_join(s->resources_dir, L"*");
    WIN32_FIND_DATAW fd;
    HANDLE h = FindFirstFileW(pat, &fd);
    free(pat);
    if (h == INVALID_HANDLE_VALUE) {
        DWORD err = GetLastError();
        if (err == ERROR_FILE_NOT_FOUND) return 1;
        return 0;
    }
    Candidate *cands = NULL;
    size_t n_cands = 0, cap_cands = 0;
    wchar_t **unknown = NULL;
    size_t n_unknown = 0, cap_unknown = 0;
    int ok = 1;
    for (;;) {
        const wchar_t *name = fd.cFileName;
        if (wcscmp(name, L".") != 0 && wcscmp(name, L"..") != 0) {
            const wchar_t *dot = wcsrchr(name, L'.');
            int managed = 0;
            char *stem_u8 = NULL;
            const char *ext = NULL;
            if (dot && dot != name) {
                const wchar_t *extw = dot + 1;
                if (wcscmp(extw, L"json") == 0) ext = "json";
                else if (wcscmp(extw, L"bin") == 0) ext = "bin";
                if (ext) {
                    size_t slen = (size_t)(dot - name);
                    char *tmp = wide_to_utf8_n(name, slen);
                    if (tmp && id_pattern_ok_n(tmp, strlen(tmp))) {
                        managed = 1;
                        stem_u8 = tmp;
                    } else {
                        free(tmp);
                    }
                }
            }
            if (managed) {
                Candidate *c = NULL;
                for (size_t i = 0; i < n_cands; i++) {
                    if (strcmp(cands[i].stem, stem_u8) == 0) { c = &cands[i]; break; }
                }
                if (!c) {
                    c = arr_push((void **)&cands, &n_cands, &cap_cands, sizeof(Candidate));
                    memset(c, 0, sizeof(*c));
                    c->stem = stem_u8;
                    stem_u8 = NULL;
                }
                wchar_t *path = wcs_join(s->resources_dir, name);
                if (strcmp(ext, "json") == 0) c->json_path = path;
                else c->bin_path = path;
            } else {
                free(stem_u8);
                wchar_t **slot = arr_push((void **)&unknown, &n_unknown, &cap_unknown, sizeof(wchar_t *));
                *slot = wcs_join(s->resources_dir, name);
            }
        }
        if (!FindNextFileW(h, &fd)) {
            DWORD err = GetLastError();
            if (err != ERROR_NO_MORE_FILES) ok = 0;
            break;
        }
    }
    FindClose(h);
    if (ok) {
        for (size_t i = 0; i < n_cands; i++) {
            Candidate *c = &cands[i];
            Resource *res = NULL;
            int status = load_one(s, c->stem, c->json_path, c->bin_path, &res);
            if (status == LOAD_UNVERIFIABLE) {
                /* Keep the original files: the owner/role could not be verified
                   right now (for example the authority database was restored
                   without that user). It is not listed or served, and becomes
                   available again once verification succeeds on a later start. */
                fprintf(stderr, "warning: resource %s kept on disk but not served: identity could not be verified\n",
                        c->stem);
                fflush(stderr);
            } else if (status == LOAD_UNREADABLE) {
                /* keep files for a later startup */
            } else if (status == LOAD_CORRUPT) {
                if (c->json_path) remove_entry(c->json_path);
                if (c->bin_path) remove_entry(c->bin_path);
            } else {
                Resource **slot = arr_push((void **)&s->resources, &s->n_resources, &s->cap_resources, sizeof(Resource *));
                *slot = res;
                if (res->created_ns > s->last_ns) s->last_ns = res->created_ns;
            }
        }
    }
    for (size_t i = 0; i < n_unknown; i++) remove_entry(unknown[i]);
    for (size_t i = 0; i < n_cands; i++) {
        free(cands[i].stem);
        free(cands[i].json_path);
        free(cands[i].bin_path);
    }
    free(cands);
    for (size_t i = 0; i < n_unknown; i++) free(unknown[i]);
    free(unknown);
    return ok;
}

void sharing_set_external_identity(SharingService *s, SharingOwnerVerifier verify, void *ctx) {
    s->external_identity = 1;
    s->verify_owner = verify;
    s->verify_owner_ctx = ctx;
}

void sharing_set_limits(SharingService *s, uint64_t max_published_bytes,
                        uint64_t max_pending_bytes, uint64_t min_free_bytes) {
    if (!s) return;
    if (max_published_bytes > 0) s->max_published_bytes = max_published_bytes;
    if (max_pending_bytes > 0) s->max_pending_bytes_total = max_pending_bytes;
    if (min_free_bytes > 0) s->min_free_bytes = min_free_bytes;
}

void sharing_init(SharingService *s, const wchar_t *storage_root) {
    memset(s, 0, sizeof(*s));
    s->root = xwcsdup(storage_root);
    s->resources_dir = wcs_join(storage_root, L"resources");
    s->tmp_dir = wcs_join(storage_root, L"tmp");
    s->max_published_bytes = DEFAULT_MAX_PUBLISHED_BYTES;
    s->max_pending_bytes_total = DEFAULT_MAX_PENDING_BYTES_TOTAL;
    s->min_free_bytes = DEFAULT_MIN_FREE_BYTES;
    InitializeCriticalSection(&s->lock);
    random_bytes(s->cursor_key, sizeof(s->cursor_key));
}
void sharing_destroy(SharingService *s) {
    for (size_t i = 0; i < s->n_resources; i++) free_resource(s->resources[i]);
    for (size_t i = 0; i < s->n_uploads; i++) free_ticket(s->uploads[i]);
    free(s->resources);
    free(s->uploads);
    free(s->root);
    free(s->resources_dir);
    free(s->tmp_dir);
    DeleteCriticalSection(&s->lock);
}
void sharing_load(SharingService *s) {
    for (size_t i = 0; i < s->n_resources; i++) free_resource(s->resources[i]);
    s->n_resources = 0;
    for (size_t i = 0; i < s->n_uploads; i++) free_ticket(s->uploads[i]);
    s->n_uploads = 0;
    s->last_ns = 0;
    s->ready = 0;
    if (path_is_link(s->root) || path_is_link(s->resources_dir)) return;
    if (!mkdir_p(s->resources_dir)) return;
    remove_entry(s->tmp_dir);
    if (!scan_resources(s)) {
        for (size_t i = 0; i < s->n_resources; i++) free_resource(s->resources[i]);
        s->n_resources = 0;
        s->last_ns = 0;
        return;
    }
    s->ready = 1;
}
int sharing_ready(SharingService *s) { return s->ready; }

/* ---------- pending uploads ---------- */
static void drop_upload_locked(SharingService *s, const char *upload_id) {
    wchar_t *dir = NULL;
    if (!safe_upload_dir(s, upload_id, &dir)) return;
    remove_entry(dir);
    free(dir);
}
void sharing_cleanup_locked(SharingService *s, double now) {
    if (!roots_safe(s)) return;
    size_t i = 0;
    while (i < s->n_uploads) {
        UploadTicket *t = s->uploads[i];
        if (t->expires_at <= now) {
            char *uid = xstrdup(t->upload_id);
            free_ticket(t);
            for (size_t j = i; j + 1 < s->n_uploads; j++) s->uploads[j] = s->uploads[j + 1];
            s->n_uploads--;
            drop_upload_locked(s, uid);
            free(uid);
        } else {
            i++;
        }
    }
}
Resource *sharing_find_resource_locked(SharingService *s, const char *id) {
    for (size_t i = 0; i < s->n_resources; i++) {
        if (strcmp(s->resources[i]->id, id) == 0) return s->resources[i];
    }
    return NULL;
}
UploadTicket *sharing_find_ticket_locked(SharingService *s, const char *upload_id) {
    for (size_t i = 0; i < s->n_uploads; i++) {
        if (strcmp(s->uploads[i]->upload_id, upload_id) == 0) return s->uploads[i];
    }
    return NULL;
}
int sharing_pending_quota_exceeded_locked(SharingService *s, const char *user, const char *space,
                                           uint64_t add_size) {
    int count = 0, total_count = 0;
    uint64_t total = 0, total_bytes = 0;
    const char *sp = space && space[0] ? space : LOCAL_SPACE;
    for (size_t i = 0; i < s->n_uploads; i++) {
        UploadTicket *t = s->uploads[i];
        if (t->state != TICKET_OPEN) continue;
        total_count++;
        total_bytes += t->size;
        if (strcmp(t->space, sp) == 0 && strcmp(t->owner, user) == 0) {
            count++;
            total += t->size;
        }
    }
    if (count >= MAX_PENDING_UPLOADS || total_count >= MAX_PENDING_UPLOADS_TOTAL) return 1;
    if (total + add_size > MAX_PENDING_BYTES) return 1;
    if (total_bytes + add_size > s->max_pending_bytes_total) return 1;
    return 0;
}

int sharing_published_quota_exceeded_locked(SharingService *s, const char *space, uint64_t add_size) {
    const char *sp = space && space[0] ? space : LOCAL_SPACE;
    uint64_t total = 0;
    uint64_t limit = s->max_published_bytes ? s->max_published_bytes : DEFAULT_MAX_PUBLISHED_BYTES;
    for (size_t i = 0; i < s->n_resources; i++) {
        Resource *r = s->resources[i];
        if (strcmp(r->space, sp) == 0) total += r->size;
    }
    if (add_size > limit || total > limit - add_size) return 1;
    return 0;
}

int sharing_disk_space_low_locked(SharingService *s, uint64_t add_size) {
    ULARGE_INTEGER avail, total, free_bytes;
    uint64_t margin = s->min_free_bytes ? s->min_free_bytes : DEFAULT_MIN_FREE_BYTES;
    if (!GetDiskFreeSpaceExW(s->root, &avail, &total, &free_bytes)) return 1;
    if (add_size > UINT64_MAX - margin) return 1;
    return avail.QuadPart < margin + add_size;
}
int sharing_prepare_upload_locked(SharingService *s, const char *upload_id) {
    wchar_t *dir = NULL;
    if (!safe_upload_dir(s, upload_id, &dir)) return 0;
    int ok = mkdir_p(dir);
    if (ok && path_is_link(dir)) ok = 0;
    free(dir);
    return ok;
}
UploadTicket *sharing_add_ticket_locked(SharingService *s, const char *upload_id, const char *owner,
    const char *role, const char *space, const char *token_digest, const char *kind, const char *title, size_t title_len,
    const char *description, size_t description_len, const char *file_name, uint64_t size, const char *sha256) {
    UploadTicket *t = xcalloc(1, sizeof(UploadTicket));
    t->upload_id = xstrdup(upload_id);
    t->space = xstrdup(space && space[0] ? space : LOCAL_SPACE);
    t->owner = xstrdup(owner);
    t->role = xstrdup(role);
    t->token_digest = xstrdup(token_digest);
    t->kind = xstrdup(kind);
    t->title = xstrndup(title, title_len);
    t->title_len = title_len;
    t->description = xstrndup(description, description_len);
    t->description_len = description_len;
    t->file_name = xstrdup(file_name);
    t->size = size;
    t->sha256 = xstrdup(sha256);
    double now = monotonic_seconds();
    t->created_at = now;
    t->expires_at = now + TICKET_TTL;
    t->part_count = 0;
    t->received = 0;
    t->state = TICKET_OPEN;
    t->resource_id = NULL;
    UploadTicket **slot = arr_push((void **)&s->uploads, &s->n_uploads, &s->cap_uploads, sizeof(UploadTicket *));
    *slot = t;
    return t;
}
int sharing_write_part_locked(SharingService *s, const char *upload_id, int index, const unsigned char *data, size_t len) {
    wchar_t *path = NULL;
    if (!safe_part_path(s, upload_id, index, &path)) return 0;
    int ok = atomic_write_file(path, data, len, 0);
    free(path);
    return ok;
}
int sharing_read_part_locked(SharingService *s, const char *upload_id, int index, unsigned char **out, size_t *out_len) {
    wchar_t *path = NULL;
    if (!safe_part_path(s, upload_id, index, &path)) return SH_STORAGE;
    unsigned char *data = NULL;
    size_t dlen = 0;
    int rr = path_read_file(path, &data, &dlen);
    free(path);
    if (rr != 0) return SH_STORAGE;
    *out = data;
    *out_len = dlen;
    return SH_OK;
}
int sharing_assemble_parts_locked(SharingService *s, UploadTicket *ticket, unsigned char **out, size_t *out_len) {
    if (!roots_safe(s)) return SH_STORAGE;
    StrBuf all;
    sb_init(&all);
    uint64_t remaining = ticket->size;
    for (int index = 0; index < ticket->part_count; index++) {
        uint64_t expected = remaining < PART_SIZE ? remaining : PART_SIZE;
        if (expected == 0) { sb_free(&all); return SH_INVALID; }
        unsigned char *chunk = NULL;
        size_t clen = 0;
        int rr = sharing_read_part_locked(s, ticket->upload_id, index, &chunk, &clen);
        if (rr != SH_OK) { sb_free(&all); return SH_STORAGE; }
        if ((uint64_t)clen != expected) { free(chunk); sb_free(&all); return SH_INVALID; }
        sb_append(&all, chunk, clen);
        free(chunk);
        remaining -= expected;
    }
    if (remaining != 0) { sb_free(&all); return SH_INVALID; }
    sb_reserve(&all, 0);
    all.data[all.len] = 0;
    size_t total = all.len;
    *out = (unsigned char *)sb_detach(&all);
    *out_len = total;
    return SH_OK;
}
void sharing_fail_upload_locked(SharingService *s, UploadTicket *ticket) {
    ticket->state = TICKET_FAILED;
    ticket->part_count = 0;
    ticket->received = 0;
    drop_upload_locked(s, ticket->upload_id);
}

/* ---------- published resources ---------- */
static void append_resource_meta(StrBuf *sb, const Resource *r) {
    sb_append_cstr(sb, "{\"v\":1,\"id\":");
    sb_append_json_string(sb, r->id, strlen(r->id));
    sb_append_cstr(sb, ",\"space\":");
    sb_append_json_string(sb, r->space, strlen(r->space));
    sb_append_cstr(sb, ",\"owner\":");
    sb_append_json_string(sb, r->owner, strlen(r->owner));
    sb_append_cstr(sb, ",\"role\":");
    sb_append_json_string(sb, r->role, strlen(r->role));
    sb_append_cstr(sb, ",\"kind\":");
    sb_append_json_string(sb, r->kind, strlen(r->kind));
    sb_append_cstr(sb, ",\"title\":");
    sb_append_json_string(sb, r->title, r->title_len);
    sb_append_cstr(sb, ",\"description\":");
    sb_append_json_string(sb, r->description, r->description_len);
    sb_append_cstr(sb, ",\"fileName\":");
    sb_append_json_string(sb, r->file_name, strlen(r->file_name));
    sb_append_cstr(sb, ",\"size\":");
    sb_append_u64(sb, r->size);
    sb_append_cstr(sb, ",\"sha256\":");
    sb_append_json_string(sb, r->sha256, strlen(r->sha256));
    sb_append_cstr(sb, ",\"createdNs\":");
    sb_append_u128(sb, r->created_ns);
    sb_append_cstr(sb, ",\"createdAt\":");
    sb_append_json_string(sb, r->created_at, strlen(r->created_at));
    sb_append_char(sb, '}');
}
int sharing_publish_locked(SharingService *s, Resource *r, const unsigned char *data, size_t len) {
    StrBuf payload;
    sb_init(&payload);
    append_resource_meta(&payload, r);
    size_t blen = strlen(r->id) + 5;
    size_t mlen = strlen(r->id) + 6;
    char *bname = xmalloc(blen);
    char *mname = xmalloc(mlen);
    snprintf(bname, blen, "%s.bin", r->id);
    snprintf(mname, mlen, "%s.json", r->id);
    wchar_t *blob = NULL, *meta = NULL;
    int ok = 0;
    if (safe_resource_path(s, bname, &blob) && safe_resource_path(s, mname, &meta)) {
        if (atomic_write_file(blob, data, len, 1)) {
            if (atomic_write_file(meta, payload.data, payload.len, 1)) {
                ok = 1;
            } else {
                DeleteFileW(blob);
            }
        }
    }
    free(blob); free(meta); free(bname); free(mname); sb_free(&payload);
    return ok;
}
void sharing_add_resource_locked(SharingService *s, Resource *r) {
    Resource **slot = arr_push((void **)&s->resources, &s->n_resources, &s->cap_resources, sizeof(Resource *));
    *slot = r;
}
int sharing_read_resource_locked(SharingService *s, Resource *r, unsigned char **out, size_t *out_len) {
    size_t nlen = strlen(r->id) + 5;
    char *bname = xmalloc(nlen);
    snprintf(bname, nlen, "%s.bin", r->id);
    wchar_t *path = NULL;
    int has = safe_resource_path(s, bname, &path);
    free(bname);
    if (!has) return SH_STORAGE;
    unsigned char *data = NULL;
    size_t dlen = 0;
    int rr = path_read_file(path, &data, &dlen);
    free(path);
    if (rr == -1) return SH_CORRUPT;
    if (rr != 0) return SH_STORAGE;
    if ((uint64_t)dlen != r->size) { free(data); return SH_CORRUPT; }
    unsigned char digest[32];
    char hex[65];
    if (!sha256_buf(data, dlen, digest)) { free(data); return SH_STORAGE; }
    hex_lower(digest, 32, hex);
    if (strcmp(hex, r->sha256) != 0) { free(data); return SH_CORRUPT; }
    *out = data;
    *out_len = dlen;
    return SH_OK;
}
static void remove_resource_at(SharingService *s, size_t idx) {
    free_resource(s->resources[idx]);
    for (size_t j = idx; j + 1 < s->n_resources; j++) s->resources[j] = s->resources[j + 1];
    s->n_resources--;
}
static void remove_ticket_at(SharingService *s, size_t idx) {
    free_ticket(s->uploads[idx]);
    for (size_t j = idx; j + 1 < s->n_uploads; j++) s->uploads[j] = s->uploads[j + 1];
    s->n_uploads--;
}
static void forget_resource_locked(SharingService *s, Resource *r) {
    size_t blen = strlen(r->id) + 5, mlen = strlen(r->id) + 6;
    char *bname = xmalloc(blen), *mname = xmalloc(mlen);
    snprintf(bname, blen, "%s.bin", r->id);
    snprintf(mname, mlen, "%s.json", r->id);
    wchar_t *meta = NULL, *blob = NULL;
    int has_meta = safe_resource_path(s, mname, &meta);
    int has_blob = has_meta ? safe_resource_path(s, bname, &blob) : 0;
    free(bname); free(mname);
    if (!has_meta || !has_blob) {
        free(meta); free(blob);
        return;
    }
    for (size_t i = 0; i < s->n_resources; i++) {
        if (s->resources[i] == r) { remove_resource_at(s, i); break; }
    }
    DeleteFileW(meta);
    remove_entry(blob);
    free(meta); free(blob);
}
void sharing_forget_resource_locked(SharingService *s, Resource *r) {
    forget_resource_locked(s, r);
}
int sharing_withdraw_locked(SharingService *s, const char *resource_id) {
    size_t blen = strlen(resource_id) + 5, mlen = strlen(resource_id) + 6;
    char *bname = xmalloc(blen), *mname = xmalloc(mlen);
    snprintf(bname, blen, "%s.bin", resource_id);
    snprintf(mname, mlen, "%s.json", resource_id);
    wchar_t *meta = NULL, *blob = NULL;
    int ok = 0;
    if (safe_resource_path(s, mname, &meta) && safe_resource_path(s, bname, &blob)) {
        if (DeleteFileW(meta)) ok = 1;
        else {
            DWORD err = GetLastError();
            if (err == ERROR_FILE_NOT_FOUND || err == ERROR_PATH_NOT_FOUND) ok = 1;
            else ok = 0;
        }
        if (ok) remove_entry(blob);
    }
    free(bname); free(mname); free(meta); free(blob);
    if (!ok) return 0;
    for (size_t i = 0; i < s->n_resources; i++) {
        if (strcmp(s->resources[i]->id, resource_id) == 0) { remove_resource_at(s, i); break; }
    }
    size_t i = 0;
    while (i < s->n_uploads) {
        UploadTicket *t = s->uploads[i];
        if (t->resource_id && strcmp(t->resource_id, resource_id) == 0) {
            char *uid = xstrdup(t->upload_id);
            remove_ticket_at(s, i);
            drop_upload_locked(s, uid);
            free(uid);
        } else {
            i++;
        }
    }
    return 1;
}
void sharing_mark_completed_locked(SharingService *s, UploadTicket *ticket, const char *resource_id) {
    ticket->state = TICKET_COMPLETED;
    free(ticket->resource_id);
    ticket->resource_id = xstrdup(resource_id);
    drop_upload_locked(s, ticket->upload_id);
}
unsigned __int128 sharing_next_ns_locked(SharingService *s) {
    unsigned __int128 now = (unsigned __int128)now_unix_ns_precise();
    if (now <= s->last_ns) now = s->last_ns + 1;
    s->last_ns = now;
    return now;
}

/* ---------- session digest & cursors ---------- */
int sharing_session_digest(const char *token, size_t len, char out_hex[65]) {
    static const char prefix[] = "finedu-sharing-session-v1:";
    size_t plen = strlen(prefix);
    unsigned char *buf = xmalloc(plen + len);
    memcpy(buf, prefix, plen);
    if (len) memcpy(buf + plen, token, len);
    unsigned char digest[32];
    int ok = sha256_buf(buf, plen + len, digest);
    free(buf);
    if (!ok) return 0;
    hex_lower(digest, 32, out_hex);
    return 1;
}
int sharing_revoke_session(SharingService *s, const char *token, size_t len) {
    char digest[65];
    if (!sharing_session_digest(token, len, digest)) return 0;
    EnterCriticalSection(&s->lock);
    size_t i = 0;
    while (i < s->n_uploads) {
        UploadTicket *t = s->uploads[i];
        if (strcmp(t->token_digest, digest) == 0) {
            char *uid = xstrdup(t->upload_id);
            remove_ticket_at(s, i);
            drop_upload_locked(s, uid);
            free(uid);
        } else {
            i++;
        }
    }
    LeaveCriticalSection(&s->lock);
    return 1;
}
static void build_filters_json(StrBuf *out, const char *space, const char *kind, const char *q, size_t q_len, int mine) {
    sb_append_char(out, '[');
    sb_append_json_string(out, space ? space : LOCAL_SPACE, strlen(space ? space : LOCAL_SPACE));
    sb_append_char(out, ',');
    if (kind) sb_append_json_string(out, kind, strlen(kind));
    else sb_append_cstr(out, "null");
    sb_append_char(out, ',');
    sb_append_json_string(out, q ? q : "", q_len);
    sb_append_char(out, ',');
    sb_append_cstr(out, mine ? "true" : "false");
    sb_append_char(out, ']');
}
static char *make_cursor(SharingService *s, const Resource *r, const char *user, const char *space,
                         const char *kind, const char *q, size_t q_len, int mine) {
    StrBuf filters;
    sb_init(&filters);
    build_filters_json(&filters, space, kind, q, q_len, mine);
    unsigned char fdigest[32];
    char fhex[65];
    sha256_buf(filters.data ? filters.data : "", filters.len, fdigest);
    hex_lower(fdigest, 32, fhex);
    sb_free(&filters);
    StrBuf raw;
    sb_init(&raw);
    sb_append_cstr(&raw, "{\"v\":1,\"s\":[");
    sb_append_json_string(&raw, space ? space : LOCAL_SPACE, strlen(space ? space : LOCAL_SPACE));
    sb_append_char(&raw, ',');
    sb_append_json_string(&raw, user, strlen(user));
    sb_append_cstr(&raw, "],\"f\":");
    sb_append_json_string(&raw, fhex, 64);
    sb_append_cstr(&raw, ",\"k\":[");
    sb_append_u128(&raw, r->created_ns);
    sb_append_char(&raw, ',');
    sb_append_json_string(&raw, r->id, strlen(r->id));
    sb_append_cstr(&raw, "]}");
    unsigned char sig[32];
    hmac_sha256(s->cursor_key, sizeof(s->cursor_key), raw.data, raw.len, sig);
    char *b1 = base64url_encode((const unsigned char *)raw.data, raw.len);
    char *b2 = base64url_encode(sig, 16);
    StrBuf out;
    sb_init(&out);
    sb_append_cstr(&out, b1);
    sb_append_char(&out, '.');
    sb_append_cstr(&out, b2);
    free(b1); free(b2); sb_free(&raw);
    return sb_detach(&out);
}
static int read_cursor(SharingService *s, const char *cursor, size_t cursor_len, const char *user,
                       const char *space, const char *kind, const char *q, size_t q_len, int mine,
                       unsigned __int128 *after_ns, char after_id[96]) {
    if (cursor_len > MAX_CURSOR_LENGTH || cursor_len == 0) return 0;
    size_t dot = cursor_len;
    for (size_t i = 0; i < cursor_len; i++) {
        if (cursor[i] == '.') { dot = i; break; }
    }
    if (dot == cursor_len) return 0;
    size_t enc_len = dot;
    size_t sig_len = cursor_len - dot - 1;
    if (enc_len == 0 || sig_len == 0) return 0;
    unsigned char *raw = NULL, *sig = NULL;
    size_t raw_len = 0, sig_len_dec = 0;
    if (!base64url_decode(cursor, enc_len, &raw, &raw_len)) return 0;
    if (!base64url_decode(cursor + dot + 1, sig_len, &sig, &sig_len_dec)) { free(raw); return 0; }
    if (sig_len_dec != 16) { free(raw); free(sig); return 0; }
    unsigned char expected[32];
    if (!hmac_sha256(s->cursor_key, sizeof(s->cursor_key), raw, raw_len, expected) ||
        !ct_equal_bytes(sig, 16, expected, 16)) {
        free(raw); free(sig); return 0;
    }
    free(sig);
    JsonValue *payload = json_parse((const char *)raw, raw_len);
    free(raw);
    if (!payload) return 0;
    int ok = 0;
    if (payload->type == JSON_OBJECT && payload->nkeys == 4 &&
        json_object_get(payload, "v") && json_object_get(payload, "s") &&
        json_object_get(payload, "f") && json_object_get(payload, "k")) {
        const JsonValue *v = json_object_get(payload, "v");
        const JsonValue *sp = json_object_get(payload, "s");
        const JsonValue *f = json_object_get(payload, "f");
        const JsonValue *k = json_object_get(payload, "k");
        int good = 1;
        if (!json_uint_eq(v, 1)) good = 0;
        if (good) {
            if (sp->type != JSON_ARRAY || sp->nitems != 2 ||
                !json_str_eq_lit(sp->items[0], space ? space : LOCAL_SPACE)) good = 0;
        }
        if (good) {
            const JsonValue *u = sp->items[1];
            size_t ul = strlen(user);
            if (u->type != JSON_STRING || u->slen != ul || memcmp(u->str, user, ul) != 0) good = 0;
        }
        if (good) {
            StrBuf filters;
            sb_init(&filters);
            build_filters_json(&filters, space, kind, q, q_len, mine);
            unsigned char fd[32];
            char fhex[65];
            sha256_buf(filters.data ? filters.data : "", filters.len, fd);
            hex_lower(fd, 32, fhex);
            sb_free(&filters);
            if (!json_str_eq_lit(f, fhex)) good = 0;
        }
        if (good) {
            if (k->type != JSON_ARRAY || k->nitems != 2) good = 0;
        }
        if (good) {
            const JsonValue *ns = k->items[0];
            const JsonValue *rid = k->items[1];
            if (!json_is_nonneg_int(ns)) good = 0;
            else if (rid->type != JSON_STRING || rid->slen < 1 || rid->slen > 80 || !id_pattern_ok_n(rid->str, rid->slen)) good = 0;
            else {
                *after_ns = ns->mag;
                memcpy(after_id, rid->str, rid->slen);
                after_id[rid->slen] = 0;
            }
        }
        ok = good;
    }
    json_free(payload);
    return ok;
}
static int cmp_resource_desc(const void *pa, const void *pb) {
    const Resource *a = *(Resource * const *)pa;
    const Resource *b = *(Resource * const *)pb;
    if (a->created_ns != b->created_ns) return a->created_ns < b->created_ns ? 1 : -1;
    int c = strcmp(a->id, b->id);
    return c > 0 ? -1 : (c < 0 ? 1 : 0);
}
static void append_view(StrBuf *sb, const Resource *r, const char *user, const char *space) {
    sb_append_cstr(sb, "{\"id\":");
    sb_append_json_string(sb, r->id, strlen(r->id));
    sb_append_cstr(sb, ",\"kind\":");
    sb_append_json_string(sb, r->kind, strlen(r->kind));
    sb_append_cstr(sb, ",\"title\":");
    sb_append_json_string(sb, r->title, r->title_len);
    sb_append_cstr(sb, ",\"description\":");
    sb_append_json_string(sb, r->description, r->description_len);
    sb_append_cstr(sb, ",\"fileName\":");
    sb_append_json_string(sb, r->file_name, strlen(r->file_name));
    sb_append_cstr(sb, ",\"size\":");
    sb_append_u64(sb, r->size);
    sb_append_cstr(sb, ",\"sha256\":");
    sb_append_json_string(sb, r->sha256, strlen(r->sha256));
    sb_append_cstr(sb, ",\"author\":");
    sb_append_json_string(sb, r->owner, strlen(r->owner));
    sb_append_cstr(sb, ",\"role\":");
    sb_append_json_string(sb, r->role, strlen(r->role));
    sb_append_cstr(sb, ",\"createdAt\":");
    sb_append_json_string(sb, r->created_at, strlen(r->created_at));
    sb_append_cstr(sb, ",\"mine\":");
    sb_append_cstr(sb, strcmp(r->space, (space ? space : LOCAL_SPACE)) == 0 && strcmp(r->owner, user) == 0 ? "true" : "false");
    sb_append_char(sb, '}');
}
int sharing_list(SharingService *s, const char *user, const char *space, const char *kind, const char *q, size_t q_len,
                 int mine, int limit, const char *cursor, size_t cursor_len, StrBuf *out_body, int *out_status) {
    const char *sp = space && space[0] ? space : LOCAL_SPACE;
    EnterCriticalSection(&s->lock);
    if (!s->ready || !roots_safe(s)) {
        LeaveCriticalSection(&s->lock);
        *out_status = 503;
        return 0;
    }
    sharing_cleanup_locked(s, monotonic_seconds());
    unsigned __int128 after_ns = 0;
    char after_id[96] = { 0 };
    int has_after = 0;
    if (cursor && cursor_len > 0) {
        if (!read_cursor(s, cursor, cursor_len, user, sp, kind, q, q_len, mine, &after_ns, after_id)) {
            LeaveCriticalSection(&s->lock);
            *out_status = 422;
            return 0;
        }
        has_after = 1;
    }
    char *needle = NULL;
    size_t needle_len = 0;
    if (q_len > 0) needle = utf8_fold_n(q, q_len, &needle_len);
    int has_needle = needle && needle_len > 0;
    Resource **matches = NULL;
    size_t nm = 0, cap = 0;
    for (size_t i = 0; i < s->n_resources; i++) {
        Resource *r = s->resources[i];
        if (strcmp(r->space, sp) != 0) continue;
        if (kind && strcmp(r->kind, kind) != 0) continue;
        if (mine && strcmp(r->owner, user) != 0) continue;
        if (has_needle) {
            size_t lt = 0, ld = 0, lo = 0;
            char *ft = utf8_fold_n(r->title, r->title_len, &lt);
            char *fd = utf8_fold_n(r->description, r->description_len, &ld);
            char *fo = utf8_fold_n(r->owner, strlen(r->owner), &lo);
            int hit = bytes_contains(ft, lt, needle, needle_len) ||
                      bytes_contains(fd, ld, needle, needle_len) ||
                      bytes_contains(fo, lo, needle, needle_len);
            free(ft); free(fd); free(fo);
            if (!hit) continue;
        }
        Resource **slot = arr_push((void **)&matches, &nm, &cap, sizeof(Resource *));
        *slot = r;
    }
    free(needle);
    if (nm > 1) qsort(matches, nm, sizeof(Resource *), cmp_resource_desc);
    if (has_after) {
        size_t w = 0;
        for (size_t i = 0; i < nm; i++) {
            Resource *r = matches[i];
            int less = (r->created_ns < after_ns) ||
                       (r->created_ns == after_ns && strcmp(r->id, after_id) < 0);
            if (less) matches[w++] = r;
        }
        nm = w;
    }
    if (nm == 0) {
        sb_clear(out_body);
        sb_append_cstr(out_body, "{\"items\":[],\"nextCursor\":null}");
        free(matches);
        LeaveCriticalSection(&s->lock);
        *out_status = 200;
        return 1;
    }
    size_t count = (size_t)limit < nm ? (size_t)limit : nm;
    for (;;) {
        sb_clear(out_body);
        sb_append_cstr(out_body, "{\"items\":[");
        for (size_t i = 0; i < count; i++) {
            if (i) sb_append_char(out_body, ',');
            append_view(out_body, matches[i], user, sp);
        }
        sb_append_cstr(out_body, "],\"nextCursor\":");
        int more = nm > count;
        if (more) {
            char *cur = make_cursor(s, matches[count - 1], user, sp, kind, q, q_len, mine);
            sb_append_json_string(out_body, cur, strlen(cur));
            free(cur);
        } else {
            sb_append_cstr(out_body, "null");
        }
        sb_append_char(out_body, '}');
        if (out_body->len <= MAX_RESPONSE_BYTES || count <= 1) break;
        count--;
    }
    free(matches);
    LeaveCriticalSection(&s->lock);
    *out_status = 200;
    return 1;
}
