/* Self-contained Ed25519 (RFC 8032, PureEdDSA over SHA-512).
 *
 * Field arithmetic uses 16 little-endian 16-bit limbs in signed 64-bit
 * integers (TweetNaCl style) so the code builds with MSVC, which has no
 * __int128. Only 32-byte seeds/keys and short token messages are supported;
 * this is not a general-purpose cryptography library.
 */
#include "ed25519.h"
#include "util.h"

typedef int64_t i64;
typedef i64 fe[16];

static int g_ready = 0;
static fe g_d;        /* -121665 / 121666 */
static fe g_d2;       /* 2 * d */
static fe g_i;        /* sqrt(-1) = 2^((p-1)/4) */
static fe g_bx, g_by; /* base point */

static int fe_neq(const fe a, const fe b);

static void fe_zero(fe o)
{
    memset(o, 0, sizeof(fe));
}

static void fe_one(fe o)
{
    fe_zero(o);
    o[0] = 1;
}

static void fe_copy(fe o, const fe a)
{
    memcpy(o, a, sizeof(fe));
}

static void fe_setint(fe o, uint64_t v)
{
    fe_zero(o);
    o[0] = (i64)(v & 0xffff);
    o[1] = (i64)((v >> 16) & 0xffff);
    o[2] = (i64)((v >> 32) & 0xffff);
    o[3] = (i64)((v >> 48) & 0xffff);
}

static void car25519(fe o)
{
    for (int i = 0; i < 16; i++) {
        i64 c;
        o[i] += (i64)1 << 16;
        c = o[i] >> 16;
        /* (i+1)*(i<15) is 0 when i==15, wrapping the carry into limb 0 times 38 */
        o[(i + 1) * (i < 15)] += c - 1 + 37 * (c - 1) * (i == 15);
        o[i] -= c << 16;
    }
}

static void sel25519(fe p, fe q, int b)
{
    i64 c = ~(i64)(b - 1);
    for (int i = 0; i < 16; i++) {
        i64 t = c & (p[i] ^ q[i]);
        p[i] ^= t;
        q[i] ^= t;
    }
}

static void fe_add(fe o, const fe a, const fe b)
{
    for (int i = 0; i < 16; i++) o[i] = a[i] + b[i];
}

static void fe_sub(fe o, const fe a, const fe b)
{
    for (int i = 0; i < 16; i++) o[i] = a[i] - b[i];
}

static void fe_mul(fe o, const fe a, const fe b)
{
    i64 t[31];
    for (int i = 0; i < 31; i++) t[i] = 0;
    for (int i = 0; i < 16; i++) {
        for (int j = 0; j < 16; j++) t[i + j] += a[i] * b[j];
    }
    for (int i = 0; i < 15; i++) t[i] += 38 * t[i + 16];
    for (int i = 0; i < 16; i++) o[i] = t[i];
    car25519(o);
    car25519(o);
}

static void fe_sq(fe o, const fe a)
{
    fe_mul(o, a, a);
}

static void fe_pack(unsigned char out[32], const fe n)
{
    fe t, m;
    int i, j, b;
    for (i = 0; i < 16; i++) t[i] = n[i];
    car25519(t);
    car25519(t);
    car25519(t);
    for (j = 0; j < 2; j++) {
        m[0] = t[0] - 0xffed;
        for (i = 1; i < 15; i++) {
            m[i] = t[i] - 0xffff - ((m[i - 1] >> 16) & 1);
            m[i - 1] &= 0xffff;
        }
        m[15] = t[15] - 0x7fff - ((m[14] >> 16) & 1);
        b = (int)((m[15] >> 16) & 1);
        m[14] &= 0xffff;
        sel25519(t, m, 1 - b);
    }
    for (i = 0; i < 16; i++) {
        out[2 * i] = (unsigned char)(t[i] & 0xff);
        out[2 * i + 1] = (unsigned char)((t[i] >> 8) & 0xff);
    }
}

static void fe_unpack(fe o, const unsigned char *n)
{
    for (int i = 0; i < 16; i++) o[i] = (i64)n[2 * i] + ((i64)n[2 * i + 1] << 8);
    o[15] &= 0x7fff;
}

static int fe_neq(const fe a, const fe b)
{
    unsigned char c[32], d[32];
    fe_pack(c, a);
    fe_pack(d, b);
    return memcmp(c, d, 32) != 0;
}

static int par25519(const fe a)
{
    unsigned char d[32];
    fe_pack(d, a);
    return d[0] & 1;
}

/* o = a^exp mod p, exp is 32-byte little-endian */
static void fe_pow(fe o, const fe a, const unsigned char exp[32])
{
    fe r, base;
    fe_one(r);
    fe_copy(base, a);
    for (int i = 255; i >= 0; i--) {
        fe_sq(r, r);
        if ((exp[i / 8] >> (i & 7)) & 1) fe_mul(r, r, base);
    }
    fe_copy(o, r);
}

static void fe_inv(fe o, const fe a)
{
    /* p - 2 = 2^255 - 21 */
    unsigned char exp[32];
    memset(exp, 0xff, sizeof(exp));
    exp[0] = 0xeb;
    exp[31] = 0x7f;
    fe_pow(o, a, exp);
}

static void fe_pow2523(fe o, const fe a)
{
    /* (p - 5) / 8 = 2^252 - 3 (TweetNaCl addition chain in point_unpackneg) */
    unsigned char exp[32];
    memset(exp, 0xff, sizeof(exp));
    exp[0] = 0xfd;
    exp[31] = 0x0f;
    fe_pow(o, a, exp);
}

/* Recover the even x coordinate for a given y (same rule as the Python reference). */
static int recover_x(fe x_out, const fe y)
{
    fe y2, num, den, den_inv, xx, x, chk, one;
    fe_one(one);
    fe_sq(y2, y);
    fe_sub(num, y2, one);
    fe_mul(den, g_d, y2);
    fe_add(den, den, one);
    fe_inv(den_inv, den);
    fe_mul(xx, num, den_inv);
    {
        /* x = xx^((p + 3) / 8) = xx^(2^252 - 2) */
        unsigned char exp[32];
        memset(exp, 0xff, sizeof(exp));
        exp[0] = 0xfe;
        exp[31] = 0x0f;
        fe_pow(x, xx, exp);
    }
    fe_sq(chk, x);
    if (fe_neq(chk, xx)) {
        fe_mul(x, x, g_i);
        fe_sq(chk, x);
        if (fe_neq(chk, xx)) return 0;
    }
    if (par25519(x)) {
        fe zero;
        fe_zero(zero);
        fe_sub(x, zero, x);
    }
    fe_copy(x_out, x);
    return 1;
}

int ed25519_init(void)
{
    fe a, zero, inv, neg, five, inv5, four, y, x, two;
    unsigned char exp[32];
    if (g_ready) return 1;

    /* d = -121665 / 121666 */
    fe_zero(zero);
    fe_setint(a, 121666);
    fe_inv(inv, a);
    fe_setint(a, 121665);
    fe_sub(neg, zero, a);
    fe_mul(g_d, neg, inv);
    fe_add(g_d2, g_d, g_d);

    /* i = 2^((p-1)/4) */
    memset(exp, 0xff, sizeof(exp));
    exp[0] = 0xfb;
    exp[31] = 0x1f;
    fe_setint(two, 2);
    fe_pow(g_i, two, exp);

    /* base point: y = 4/5, x = recover_x(y) (even) */
    fe_setint(five, 5);
    fe_inv(inv5, five);
    fe_setint(four, 4);
    fe_mul(y, four, inv5);
    if (!recover_x(x, y)) return 0;
    fe_copy(g_bx, x);
    fe_copy(g_by, y);

    g_ready = 1;
    return 1;
}

/* ---------- group operations (extended coordinates X, Y, Z, T) ---------- */

static void point_add(fe p[4], const fe q[4])
{
    fe a, b, c, d, t, e, f, g, h;
    fe_sub(a, p[1], p[0]);
    fe_sub(t, q[1], q[0]);
    fe_mul(a, a, t);
    fe_add(b, p[0], p[1]);
    fe_add(t, q[0], q[1]);
    fe_mul(b, b, t);
    fe_mul(c, p[3], q[3]);
    fe_mul(c, c, g_d2);
    fe_mul(d, p[2], q[2]);
    fe_add(d, d, d);
    fe_sub(e, b, a);
    fe_sub(f, d, c);
    fe_add(g, d, c);
    fe_add(h, b, a);
    fe_mul(p[0], e, f);
    fe_mul(p[1], h, g);
    fe_mul(p[2], g, f);
    fe_mul(p[3], e, h);
}

static void point_cswap(fe p[4], fe q[4], int b)
{
    for (int i = 0; i < 4; i++) sel25519(p[i], q[i], b);
}

static void point_pack(unsigned char out[32], const fe p[4])
{
    fe tx, ty, zi;
    fe_inv(zi, p[2]);
    fe_mul(tx, p[0], zi);
    fe_mul(ty, p[1], zi);
    fe_pack(out, ty);
    out[31] ^= (unsigned char)(par25519(tx) << 7);
}

static void point_scalarmult(fe p[4], const fe q_in[4], const unsigned char s[32])
{
    fe q[4];
    for (int k = 0; k < 4; k++) fe_copy(q[k], q_in[k]);
    fe_zero(p[0]);
    fe_one(p[1]);
    fe_one(p[2]);
    fe_zero(p[3]);
    for (int i = 255; i >= 0; i--) {
        int b = (s[i / 8] >> (i & 7)) & 1;
        point_cswap(p, q, b);
        point_add(q, p);
        point_add(p, p);
        point_cswap(p, q, b);
    }
}

static void point_scalarbase(fe p[4], const unsigned char s[32])
{
    fe q[4];
    fe_copy(q[0], g_bx);
    fe_copy(q[1], g_by);
    fe_one(q[2]);
    fe_mul(q[3], g_bx, g_by);
    point_scalarmult(p, q, s);
}

/* Decode -A: returns 0 on success */
static int point_unpackneg(fe r[4], const unsigned char p[32])
{
    fe t, chk, num, den, den2, den4, den6, one, zero, y;
    fe_one(one);
    fe_zero(zero);
    fe_one(r[2]);
    fe_unpack(y, p);
    fe_copy(r[1], y);
    fe_sq(num, y);
    fe_mul(den, num, g_d);
    fe_sub(num, num, one);
    fe_add(den, den, one);
    fe_sq(den2, den);
    fe_sq(den4, den2);
    fe_mul(den6, den4, den2);
    fe_mul(t, den6, num);
    fe_mul(t, t, den);
    fe_pow2523(t, t);
    fe_mul(t, t, num);
    fe_mul(t, t, den);
    fe_mul(t, t, den);
    fe_mul(r[0], t, den);
    fe_sq(chk, r[0]);
    fe_mul(chk, chk, den);
    if (fe_neq(chk, num)) fe_mul(r[0], r[0], g_i);
    fe_sq(chk, r[0]);
    fe_mul(chk, chk, den);
    if (fe_neq(chk, num)) return -1;
    if (par25519(r[0]) == (p[31] >> 7)) fe_sub(r[0], zero, r[0]);
    fe_mul(r[3], r[0], r[1]);
    return 0;
}

/* ---------- scalar arithmetic modulo L ---------- */

static const i64 L_ORDER[32] = {
    0xed, 0xd3, 0xf5, 0x5c, 0x1a, 0x63, 0x12, 0x58,
    0xd6, 0x9c, 0xf7, 0xa2, 0xde, 0xf9, 0xde, 0x14,
    0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x10
};

static void modL(unsigned char *r, i64 x[64])
{
    i64 carry;
    int i, j;
    for (i = 63; i >= 32; --i) {
        carry = 0;
        for (j = i - 32; j < i - 12; ++j) {
            x[j] += carry - 16 * x[i] * L_ORDER[j - (i - 32)];
            carry = (x[j] + 128) >> 8;
            x[j] -= carry << 8;
        }
        x[j] += carry;
        x[i] = 0;
    }
    carry = 0;
    for (j = 0; j < 32; ++j) {
        x[j] += carry - (x[31] >> 4) * L_ORDER[j];
        carry = x[j] >> 8;
        x[j] &= 255;
    }
    for (j = 0; j < 32; ++j) x[j] -= carry * L_ORDER[j];
    for (i = 0; i < 32; ++i) {
        x[i + 1] += x[i] >> 8;
        r[i] = (unsigned char)(x[i] & 255);
    }
}

static void sc_reduce64(unsigned char r[64])
{
    i64 x[64];
    for (int i = 0; i < 64; i++) x[i] = (i64)(unsigned char)r[i];
    memset(r, 0, 64);
    modL(r, x);
}

static void clamp_scalar(unsigned char s[32])
{
    s[0] &= 248;
    s[31] &= 127;
    s[31] |= 64;
}

int ed25519_public_key(const unsigned char seed[32], unsigned char public_key[32])
{
    unsigned char d[64], scalar[32];
    fe p[4];
    if (!g_ready && !ed25519_init()) return 0;
    if (!sha512_parts(seed, 32, NULL, 0, NULL, 0, d)) return 0;
    memcpy(scalar, d, 32);
    clamp_scalar(scalar);
    point_scalarbase(p, scalar);
    point_pack(public_key, p);
    return 1;
}

int ed25519_sign(const unsigned char seed[32], const unsigned char *msg, size_t msg_len,
                 unsigned char signature[64])
{
    unsigned char d[64], scalar[32], prefix[32], pub[32], r[64], h[64];
    i64 x[64];
    fe p[4];
    if (!g_ready && !ed25519_init()) return 0;
    if (!sha512_parts(seed, 32, NULL, 0, NULL, 0, d)) return 0;
    memcpy(scalar, d, 32);
    clamp_scalar(scalar);
    memcpy(prefix, d + 32, 32);

    point_scalarbase(p, scalar);
    point_pack(pub, p);

    /* r = H(prefix || msg) mod L */
    if (!sha512_parts(prefix, 32, msg, msg_len, NULL, 0, r)) return 0;
    sc_reduce64(r);

    /* R = r * B */
    point_scalarbase(p, r);
    point_pack(signature, p);

    /* h = H(R || pub || msg) mod L */
    if (!sha512_parts(signature, 32, pub, 32, msg, msg_len, h)) return 0;
    sc_reduce64(h);

    /* S = (r + h * a) mod L */
    memset(x, 0, sizeof(x));
    for (int i = 0; i < 32; i++) x[i] = (i64)r[i];
    for (int i = 0; i < 32; i++) {
        for (int j = 0; j < 32; j++) x[i + j] += (i64)h[i] * (i64)scalar[j];
    }
    modL(signature + 32, x);
    return 1;
}

static int sc_is_canonical(const unsigned char s[32])
{
    static const unsigned char l_bytes[32] = {
        0xed, 0xd3, 0xf5, 0x5c, 0x1a, 0x63, 0x12, 0x58,
        0xd6, 0x9c, 0xf7, 0xa2, 0xde, 0xf9, 0xde, 0x14,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x10
    };
    for (int i = 31; i >= 0; i--) {
        if (s[i] < l_bytes[i]) return 1;
        if (s[i] > l_bytes[i]) return 0;
    }
    return 0; /* equal to L is not canonical */
}

int ed25519_verify(const unsigned char public_key[32], const unsigned char *msg, size_t msg_len,
                   const unsigned char signature[64])
{
    unsigned char h[64], packed[32];
    fe p[4], q[4];
    if (!g_ready && !ed25519_init()) return 0;
    if (!sc_is_canonical(signature + 32)) return 0;
    if (point_unpackneg(q, public_key) != 0) return 0;
    if (!sha512_parts(signature, 32, public_key, 32, msg, msg_len, h)) return 0;
    sc_reduce64(h);
    /* q holds -A; [h]q = -hA, plus [S]B gives R (because R = S*B - h*A) */
    point_scalarmult(p, q, h);
    point_scalarbase(q, signature + 32);
    point_add(p, q);
    point_pack(packed, p);
    return ct_equal(packed, 32, signature, 32);
}
