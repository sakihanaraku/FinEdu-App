#ifndef FINEDU_JSON_H
#define FINEDU_JSON_H

#include <stddef.h>

typedef enum {
    J_NULL,
    J_BOOL,
    J_INT,
    J_FLOAT,
    J_STR,
    J_ARR,
    J_OBJ
} JType;

typedef struct JVal JVal;
struct JVal {
    JType type;
    int boolean;
    long long inum; /* J_INT */
    char *str;      /* J_STR (NUL terminated, may contain embedded NUL if slen larger) */
    size_t slen;
    JVal **items;   /* J_ARR */
    size_t nitems;
    char **keys;    /* J_OBJ */
    size_t *key_lens;
    JVal **vals;
    size_t npairs;
};

/* Strict parse: rejects duplicate keys, NaN/Infinity, trailing data, bad escapes. */
JVal *json_parse(const char *data, size_t len);
void json_free(JVal *v);
const JVal *json_get(const JVal *obj, const char *key);
int json_str_eq(const JVal *v, const char *s);
int json_exact_keys(const JVal *obj, const char *const *required, size_t nreq,
                    const char *const *optional, size_t nopt);

#endif
