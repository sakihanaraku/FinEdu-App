/* Private binary pipe only. The parent handles DPAPI persistence and remote
   confirmation between password proof and one-shot session activation. */
#include "accounts.h"
#include "crypto.h"
#include <windows.h>
#include <fcntl.h>
#include <io.h>
#include <stdio.h>
#include <time.h>

typedef struct Session {
    struct Session *next;
    char token[52];
    char *name;
    uint64_t expires, seen, deadline;
} Session;

static Session *head;
static char *pending;
static ULONGLONG proof_until;

static void drop(Session **p) {
    Session *s = *p;
    *p = s->next;
    free(s->name);
    SecureZeroMemory(s, sizeof(*s));
    free(s);
}

static int activate(const char *name, int offline, uint64_t expires, uint64_t remaining,
                    unsigned char *out) {
    ULONGLONG tick = GetTickCount64();
    uint64_t now = (uint64_t)time(NULL);
    int ok = pending && !strcmp(name, pending) && tick < proof_until;
    free(pending);
    pending = NULL;
    if (!ok) return LOGIN_INVALID;
    uint64_t cap = 30 * 86400ULL;
    if (offline && (expires <= now || !remaining || remaining > cap))
        return LOGIN_INVALID;
    if (!offline && (expires || remaining)) return LOGIN_INVALID;
    Session *s = xcalloc(1, sizeof(*s));
    s->name = xstrdup(name);
    s->expires = expires;
    s->seen = now;
    s->deadline = tick + remaining * 1000;
    unsigned char raw[32];
    random_bytes(raw, sizeof(raw));
    char *encoded = base64url_encode(raw, sizeof(raw));
    snprintf(s->token, sizeof(s->token), "%s%s", offline ? "offline." : "", encoded);
    free(encoded);
    int online = 0;
    for (Session **p = &head; *p;) {
        Session *old = *p;
        if ((offline && old->expires && !strcmp(name, old->name)) ||
            (!offline && !old->expires && ++online >= 8)) drop(p);
        else p = &old->next;
    }
    s->next = head;
    head = s;
    memcpy(out, s->token, sizeof(s->token));
    return LOGIN_OK;
}

static int lookup(char op, const char *token, size_t len) {
    for (Session **p = &head; *p; p = &(*p)->next) {
        Session *s = *p;
        if (!ct_equal_bytes(s->token, strlen(s->token), token, len)) continue;
        if (op == 'D') {
            drop(p);
            return LOGIN_OK;
        }
        if ((op == 'L') != !!s->expires) return LOGIN_INVALID;
        if (s->expires) {
            uint64_t now = (uint64_t)time(NULL);
            if (now >= s->expires || now + 120 < s->seen || GetTickCount64() >= s->deadline) {
                drop(p);
                return LOGIN_INVALID;
            }
            if (now > s->seen) s->seen = now;
        }
        return LOGIN_OK;
    }
    return LOGIN_INVALID;
}

int main(int argc, char **argv) {
    if (argc != 2 || !crypto_global_init()) return 1;
    _setmode(_fileno(stdin), _O_BINARY);
    _setmode(_fileno(stdout), _O_BINARY);
    setvbuf(stdin, NULL, _IONBF, 0);
    int need = MultiByteToWideChar(CP_UTF8, 0, argv[1], -1, NULL, 0);
    wchar_t *db = need ? xcalloc((size_t)need, sizeof(wchar_t)) : NULL;
    if (!db || !MultiByteToWideChar(CP_UTF8, 0, argv[1], -1, db, need)) {
        free(db);
        return 1;
    }
    Auth *auth = auth_create(db);
    free(db);
    /* <cHHQQ: operation, name/token length, password length, expiry, seconds left.
       Reply: one status byte and 52 bytes of salt/token/zero padding. */
    unsigned char h[21], pwd[512] = {0};
    char name[4097];
    while (fread(h, 1, sizeof(h), stdin) == sizeof(h)) {
        uint16_t n, m;
        uint64_t expires, remaining;
        memcpy(&n, h + 1, 2);
        memcpy(&m, h + 3, 2);
        memcpy(&expires, h + 5, 8);
        memcpy(&remaining, h + 13, 8);
        if (n >= sizeof(name) || m > sizeof(pwd) || fread(name, 1, n, stdin) != n ||
            fread(pwd, 1, m, stdin) != m) break;
        name[n] = 0;
        unsigned char reply[53] = {LOGIN_INVALID};
        char op = h[0];
        if (op == 'P' || op == 'K') {
            free(pending);
            pending = NULL;
            char *issued = NULL;
            if (m) reply[0] = auth_login(auth, name, n, pwd, m, &issued, reply + 1);
            free(issued);
            if (reply[0] == LOGIN_OK && op == 'P') {
                pending = xstrdup(name);
                proof_until = GetTickCount64() + 120000;
            }
        } else if (!memchr(name, 0, n) && (op == 'A' || op == 'O')) {
            reply[0] = activate(name, op == 'O', expires, remaining, reply + 1);
        } else if (op == 'V' || op == 'L' || op == 'D') {
            reply[0] = lookup(op, name, n);
        }
        SecureZeroMemory(pwd, sizeof(pwd));
        if (fwrite(reply, 1, sizeof(reply), stdout) != sizeof(reply) || fflush(stdout)) break;
    }
    SecureZeroMemory(pwd, sizeof(pwd));
    while (head) drop(&head);
    free(pending);
    auth_destroy(auth);
    return 0;
}
