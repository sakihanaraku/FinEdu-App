#ifndef FINEDU_SHARING_SERVER_API_H
#define FINEDU_SHARING_SERVER_API_H

#include "sharing.h"

/* Programmatic entry points for the sharing HTTP server. The standalone test
   server uses the legacy (local account) mode through main(); a unified server
   embeds the sharing routes in external mode, where the caller supplies an
   identity verifier and the request authenticates with
   "Authorization: Bearer <token>". */

typedef struct ServerCtx ServerCtx;

/* Returns 1 on success, sets *out_user to a malloc'd UTF-8 user name,
   *out_role to a static role string ("teacher" or "student") and *out_space to
   a malloc'd sharing space name (may be NULL, meaning "local"). */
typedef int (*SharingIdentityFn)(void *ctx, const char *token, size_t token_len,
                                 char **out_user, const char **out_role, char **out_space);

ServerCtx *server_ctx_external(SharingService *service, SharingIdentityFn verify, void *verify_ctx);
void server_ctx_free(ServerCtx *ctx);

/* Serve exactly one HTTP request on a connected socket and closes it. */
int server_handle_socket(ServerCtx *ctx, void *socket_handle);

#endif
