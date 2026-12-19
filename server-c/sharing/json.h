#ifndef FINEDU_JSON_H
#define FINEDU_JSON_H

#include <stddef.h>

typedef enum {
    JSON_NULL,
    JSON_BOOL,
    JSON_INT,
    JSON_FLOAT,
    JSON_STRING,
    JSON_ARRAY,
    JSON_OBJECT
} JsonType;

typedef struct JsonValue JsonValue;
struct JsonValue {
    JsonType type;
    int boolean;
    int neg;
    int fits;
    unsigned __int128 mag;
    double number;
    char *str;
    size_t slen;
    JsonValue **items;
    size_t nitems;
    char **keys;
    size_t *key_lens;
    JsonValue **values;
    size_t nkeys;
};

JsonValue *json_parse(const char *data, size_t len);
void json_free(JsonValue *v);
JsonValue *json_object_get(const JsonValue *obj, const char *key);
int json_object_has_exact_keys(const JsonValue *obj, const char * const *keys, size_t nkeys);

#endif
