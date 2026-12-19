#ifndef FINEDU_SERVER_H
#define FINEDU_SERVER_H

#include "store.h"

typedef struct {
    Store store;
    unsigned char seed[32];
    unsigned char public_key[32];
    char kid[16];
    char issuer[65];
    char admin_token[512];
    int64_t ttl_teacher;   /* offline license cap for teachers */
    int64_t ttl_student;   /* offline license cap for students */
    int64_t ttl_access;    /* short-lived online access token + license exp */
} AuthorityServer;

/* Runs the HTTP service until the process is terminated. Returns 0 on clean stop. */
int server_run(AuthorityServer *srv, const char *host, int port);

/* Serves exactly one HTTP request on a connected socket (passed as SOCKET) and
   closes it. Used by the standalone service and by the unified server. */
int authority_handle_socket(AuthorityServer *srv, void *sock_handle);

#endif
