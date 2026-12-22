/* Symbol prefix layer for linking the authority modules (server-c/authority/) into the unified server.
   The sharing server exports a few functions with the same names (json_parse,
   xmalloc, wide_to_utf8, ...), so authority translation units are compiled
   with these macros force-included (-include au_prefix.h). */
#ifndef FINEDU_AU_PREFIX_H
#define FINEDU_AU_PREFIX_H

#define json_parse au_json_parse
#define json_free au_json_free
#define json_get au_json_get
#define json_str_eq au_json_str_eq
#define json_exact_keys au_json_exact_keys

#define b64url_decode au_b64url_decode
#define b64url_encode au_b64url_encode
#define b64url_len au_b64url_len
#define buf_append au_buf_append
#define buf_detach au_buf_detach
#define buf_free au_buf_free
#define buf_i64 au_buf_i64
#define buf_init au_buf_init
#define buf_json_str au_buf_json_str
#define buf_printf au_buf_printf
#define buf_putc au_buf_putc
#define buf_puts au_buf_puts
#define buf_reserve au_buf_reserve
#define buf_u64 au_buf_u64
#define bytes_contains au_bytes_contains
#define ct_equal au_ct_equal
#define hex_lower au_hex_lower
#define py_strip au_py_strip
#define random_bytes au_random_bytes
#define sha256_parts au_sha256_parts
#define sha512_parts au_sha512_parts
#define text_cp_ok au_text_cp_ok
#define text_has_control au_text_has_control
#define utf8_count au_utf8_count
#define wide_to_utf8 au_wide_to_utf8
#define xcalloc au_xcalloc
#define xmalloc au_xmalloc
#define xrealloc au_xrealloc
#define xstrdup au_xstrdup
#define xstrndup au_xstrndup

#define ed25519_init au_ed25519_init
#define ed25519_public_key au_ed25519_public_key
#define ed25519_sign au_ed25519_sign
#define ed25519_verify au_ed25519_verify

#define tokens_key_id au_tokens_key_id
#define tokens_sign_binding au_tokens_sign_binding
#define tokens_sign_license au_tokens_sign_license
#define tokens_sign_access au_tokens_sign_access

#define store_close au_store_close
#define store_create_enrollment au_store_create_enrollment
#define store_create_user au_store_create_user
#define store_enroll au_store_enroll
#define store_epoch au_store_epoch
#define store_identify au_store_identify
#define store_license_identity au_store_license_identity
#define store_login_role au_store_login_role
#define store_login_identity au_store_login_identity
#define store_list_users au_store_list_users
#define store_open au_store_open
#define store_revoke au_store_revoke
#define store_touch_device au_store_touch_device
#define store_set_admin_token au_store_set_admin_token
#define store_get_admin_token_hash au_store_get_admin_token_hash
#define store_verify_admin_token au_store_verify_admin_token

#define server_run au_server_run
#define authority_handle_socket au_authority_handle_socket

#endif
