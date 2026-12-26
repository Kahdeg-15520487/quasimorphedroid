#include "bridge_verify.h"
#include "bridge_anchors.h"

#include <limits.h>
#include <pthread.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include <sys/stat.h>
#include <unistd.h>

/* ------------------------------------------------------------------ SHA-256 */

typedef struct {
    uint32_t state[8];
    uint64_t bitcount;
    uint8_t buf[64];
    size_t buflen;
} qsm_sha256_ctx;

static const uint32_t k_sha256[64] = {
    0x428a2f98u, 0x71374491u, 0xb5c0fbcfu, 0xe9b5dba5u, 0x3956c25bu, 0x59f111f1u, 0x923f82a4u, 0xab1c5ed5u,
    0xd807aa98u, 0x12835b01u, 0x243185beu, 0x550c7dc3u, 0x72be5d74u, 0x80deb1feu, 0x9bdc06a7u, 0xc19bf174u,
    0xe49b69c1u, 0xefbe4786u, 0x0fc19dc6u, 0x240ca1ccu, 0x2de92c6fu, 0x4a7484aau, 0x5cb0a9dcu, 0x76f988dau,
    0x983e5152u, 0xa831c66du, 0xb00327c8u, 0xbf597fc7u, 0xc6e00bf3u, 0xd5a79147u, 0x06ca6351u, 0x14292967u,
    0x27b70a85u, 0x2e1b2138u, 0x4d2c6dfcu, 0x53380d13u, 0x650a7354u, 0x766a0abbu, 0x81c2c92eu, 0x92722c85u,
    0xa2bfe8a1u, 0xa81a664bu, 0xc24b8b70u, 0xc76c51a3u, 0xd192e819u, 0xd6990624u, 0xf40e3585u, 0x106aa070u,
    0x19a4c116u, 0x1e376c08u, 0x2748774cu, 0x34b0bcb5u, 0x391c0cb3u, 0x4ed8aa4au, 0x5b9cca4fu, 0x682e6ff3u,
    0x748f82eeu, 0x78a5636fu, 0x84c87814u, 0x8cc70208u, 0x90befffau, 0xa4506cebu, 0xbef9a3f7u, 0xc67178f2u
};

static inline uint32_t rotr32(uint32_t x, uint32_t n) { return (x >> n) | (x << (32u - n)); }

static void sha256_compress(qsm_sha256_ctx *ctx, const uint8_t block[64])
{
    uint32_t w[64];
    for (int i = 0; i < 16; i++) {
        w[i] = ((uint32_t)block[i * 4] << 24) | ((uint32_t)block[i * 4 + 1] << 16)
             | ((uint32_t)block[i * 4 + 2] << 8) | (uint32_t)block[i * 4 + 3];
    }
    for (int i = 16; i < 64; i++) {
        uint32_t s0 = rotr32(w[i - 15], 7) ^ rotr32(w[i - 15], 18) ^ (w[i - 15] >> 3);
        uint32_t s1 = rotr32(w[i - 2], 17) ^ rotr32(w[i - 2], 19) ^ (w[i - 2] >> 10);
        w[i] = w[i - 16] + s0 + w[i - 7] + s1;
    }

    uint32_t a = ctx->state[0], b = ctx->state[1], c = ctx->state[2], d = ctx->state[3];
    uint32_t e = ctx->state[4], f = ctx->state[5], g = ctx->state[6], h = ctx->state[7];

    for (int i = 0; i < 64; i++) {
        uint32_t s1 = rotr32(e, 6) ^ rotr32(e, 11) ^ rotr32(e, 25);
        uint32_t ch = (e & f) ^ ((~e) & g);
        uint32_t temp1 = h + s1 + ch + k_sha256[i] + w[i];
        uint32_t s0 = rotr32(a, 2) ^ rotr32(a, 13) ^ rotr32(a, 22);
        uint32_t maj = (a & b) ^ (a & c) ^ (b & c);
        uint32_t temp2 = s0 + maj;

        h = g; g = f; f = e; e = d + temp1;
        d = c; c = b; b = a; a = temp1 + temp2;
    }

    ctx->state[0] += a; ctx->state[1] += b; ctx->state[2] += c; ctx->state[3] += d;
    ctx->state[4] += e; ctx->state[5] += f; ctx->state[6] += g; ctx->state[7] += h;
}

static void sha256_init(qsm_sha256_ctx *ctx)
{
    ctx->state[0] = 0x6a09e667u; ctx->state[1] = 0xbb67ae85u;
    ctx->state[2] = 0x3c6ef372u; ctx->state[3] = 0xa54ff53au;
    ctx->state[4] = 0x510e527fu; ctx->state[5] = 0x9b05688cu;
    ctx->state[6] = 0x1f83d9abu; ctx->state[7] = 0x5be0cd19u;
    ctx->bitcount = 0;
    ctx->buflen = 0;
}

static void sha256_update(qsm_sha256_ctx *ctx, const uint8_t *data, size_t len)
{
    ctx->bitcount += (uint64_t)len * 8u;
    if (ctx->buflen > 0) {
        size_t take = 64u - ctx->buflen;
        if (take > len) take = len;
        memcpy(ctx->buf + ctx->buflen, data, take);
        ctx->buflen += take;
        data += take;
        len -= take;
        if (ctx->buflen == 64u) {
            sha256_compress(ctx, ctx->buf);
            ctx->buflen = 0;
        }
    }
    while (len >= 64u) {
        sha256_compress(ctx, data);
        data += 64u;
        len -= 64u;
    }
    if (len > 0) {
        memcpy(ctx->buf, data, len);
        ctx->buflen = len;
    }
}

static void sha256_final(qsm_sha256_ctx *ctx, uint8_t out[32])
{
    ctx->buf[ctx->buflen++] = 0x80u;
    if (ctx->buflen > 56u) {
        memset(ctx->buf + ctx->buflen, 0, 64u - ctx->buflen);
        sha256_compress(ctx, ctx->buf);
        ctx->buflen = 0;
    }
    memset(ctx->buf + ctx->buflen, 0, 56u - ctx->buflen);
    for (int i = 0; i < 8; i++)
        ctx->buf[56 + i] = (uint8_t)(ctx->bitcount >> (56 - i * 8));
    sha256_compress(ctx, ctx->buf);
    for (int i = 0; i < 8; i++) {
        out[i * 4]     = (uint8_t)(ctx->state[i] >> 24);
        out[i * 4 + 1] = (uint8_t)(ctx->state[i] >> 16);
        out[i * 4 + 2] = (uint8_t)(ctx->state[i] >> 8);
        out[i * 4 + 3] = (uint8_t)(ctx->state[i]);
    }
}

static void wipe_bytes(void *p, size_t n)
{
    volatile uint8_t *v = (volatile uint8_t *)p;
    while (n--) *v++ = 0;
}

static int ct_equal32(const uint8_t a[32], const uint8_t b[32])
{
    uint8_t diff = 0;
    for (int i = 0; i < 32; i++) diff |= (uint8_t)(a[i] ^ b[i]);
    return diff == 0;
}

static void unmask32(uint8_t out[32], const uint8_t masked[32], const uint8_t mask[32])
{
    for (int i = 0; i < 32; i++) out[i] = (uint8_t)(masked[i] ^ mask[i]);
}

static void put_le32(uint8_t out[4], uint32_t v)
{
    out[0] = (uint8_t)(v & 0xffu);
    out[1] = (uint8_t)((v >> 8) & 0xffu);
    out[2] = (uint8_t)((v >> 16) & 0xffu);
    out[3] = (uint8_t)((v >> 24) & 0xffu);
}

static void put_le64(uint8_t out[8], uint64_t v)
{
    for (int i = 0; i < 8; i++) out[i] = (uint8_t)((v >> (i * 8)) & 0xffu);
}

static uint32_t get_le32(const uint8_t in[4])
{
    return (uint32_t)in[0]
         | ((uint32_t)in[1] << 8)
         | ((uint32_t)in[2] << 16)
         | ((uint32_t)in[3] << 24);
}

static int sha256_file(const char *path, uint8_t out[32])
{
    FILE *fp = fopen(path, "rb");
    if (!fp) return 0;
    qsm_sha256_ctx ctx;
    sha256_init(&ctx);
    uint8_t buf[16384];
    size_t total = 0;
    for (;;) {
        size_t n = fread(buf, 1, sizeof buf, fp);
        if (n > 0) {
            sha256_update(&ctx, buf, n);
            total += n;
        }
        if (n < sizeof buf) {
            int err = ferror(fp);
            fclose(fp);
            if (err || total == 0) return 0;
            break;
        }
    }
    sha256_final(&ctx, out);
    return 1;
}

/* ------------------------------------------------------------------ state */

static pthread_mutex_t g_qsm_lock = PTHREAD_MUTEX_INITIALIZER;
static int g_qsm_managed_ok = 0;
static int g_qsm_ownership_ok = 0;
static uint8_t g_qsm_session_hash[32];

static uint32_t mix_anchor_response(uint32_t nonce, const uint8_t shim[32])
{
    uint8_t hdr[8];
    put_le32(hdr, nonce);
    put_le32(hdr + 4, (uint32_t)QSM_STEAM_APPID);
    qsm_sha256_ctx ctx;
    sha256_init(&ctx);
    sha256_update(&ctx, hdr, sizeof hdr);
    sha256_update(&ctx, shim, 32);
    uint8_t digest[32];
    sha256_final(&ctx, digest);
    uint32_t r = get_le32(digest) ^ get_le32(digest + 16);
    wipe_bytes(digest, sizeof digest);
    return r == 0u ? 1u : r;
}

static uint32_t mix_session_response(uint32_t nonce, const uint8_t session[32], const uint8_t shim[32])
{
    uint8_t hdr[8];
    put_le32(hdr, nonce);
    put_le32(hdr + 4, (uint32_t)QSM_STEAM_APPID);
    qsm_sha256_ctx ctx;
    sha256_init(&ctx);
    sha256_update(&ctx, hdr, sizeof hdr);
    sha256_update(&ctx, session, 32);
    sha256_update(&ctx, shim, 32);
    uint8_t digest[32];
    sha256_final(&ctx, digest);
    uint32_t r = get_le32(digest) ^ get_le32(digest + 20);
    wipe_bytes(digest, sizeof digest);
    return r == 0u ? 1u : r;
}

static int copy_runtime_file(const char *src, const char *dst)
{
    FILE *in = fopen(src, "rb");
    if (!in) return 0;
    char tmp[PATH_MAX];
    int n = snprintf(tmp, sizeof tmp, "%s.tmp", dst);
    if (n <= 0 || (size_t)n >= sizeof tmp) { fclose(in); return 0; }
    FILE *out = fopen(tmp, "wb");
    if (!out) { fclose(in); return 0; }
    char buf[65536];
    size_t got;
    int ok = 1;
    while ((got = fread(buf, 1, sizeof buf, in)) > 0) {
        if (fwrite(buf, 1, got, out) != got) { ok = 0; break; }
    }
    if (ferror(in)) ok = 0;
    if (fflush(out) != 0) ok = 0;
    if (fclose(out) != 0) ok = 0;
    fclose(in);
    if (!ok) { unlink(tmp); return 0; }
    chmod(tmp, 0644);
    if (rename(tmp, dst) != 0) { unlink(tmp); return 0; }
    return 1;
}

/* The APK carries the port-owned runtime assemblies and extracts them next to
   the Unity data directory as files/runtime. Copy them over whatever an older
   OBB left in files/il2cpp before Mono loads the managed assemblies. */
static int install_apk_runtime(const char *managed_dir)
{
    static const char *const names[] = {
        "QuasimorphDroid.dll", "0Harmony.dll", "ZstdSharp.dll"
    };
    char base[PATH_MAX];
    int n = snprintf(base, sizeof base, "%s", managed_dir);
    if (n <= 0 || (size_t)n >= sizeof base) return 0;
    size_t len = strlen(base);
    while (len > 1 && base[len - 1] == '/') base[--len] = 0;
    char *slash = strrchr(base, '/');
    if (!slash || slash == base) return 0;
    *slash = 0;
    char runtime[PATH_MAX];
    n = snprintf(runtime, sizeof runtime, "%s/runtime", base);
    if (n <= 0 || (size_t)n >= sizeof runtime) return 0;

    for (size_t i = 0; i < sizeof names / sizeof names[0]; i++) {
        char src[PATH_MAX], dst[PATH_MAX];
        n = snprintf(src, sizeof src, "%s/%s", runtime, names[i]);
        if (n <= 0 || (size_t)n >= sizeof src) return 0;
        n = snprintf(dst, sizeof dst, "%s/%s", managed_dir, names[i]);
        if (n <= 0 || (size_t)n >= sizeof dst) return 0;
        if (!copy_runtime_file(src, dst)) return 0;
    }
    return 1;
}

static int verify_one(const char *managed_dir, const char *filename,
                      const uint8_t masked[32], const uint8_t mask[32])
{
    char path[PATH_MAX];
    int n = snprintf(path, sizeof path, "%s/%s", managed_dir, filename);
    if (n <= 0 || (size_t)n >= sizeof path) return 0;
    uint8_t got[32], want[32];
    int ok = 0;
    if (sha256_file(path, got)) {
        unmask32(want, masked, mask);
        ok = ct_equal32(got, want);
    }
    wipe_bytes(got, sizeof got);
    wipe_bytes(want, sizeof want);
    return ok;
}

int qsm_bridge_verify_managed(const char *managed_dir)
{
    if (!managed_dir || !managed_dir[0]) return 0;

    char game_path[PATH_MAX];
    struct stat st;
    int n = snprintf(game_path, sizeof game_path, "%s/Assembly-CSharp.dll", managed_dir);
    if (n <= 0 || (size_t)n >= sizeof game_path || stat(game_path, &st) != 0 || st.st_size <= 0)
        return 0;

    if (!install_apk_runtime(managed_dir)) return 0;
    int ok = verify_one(managed_dir, "QuasimorphDroid.dll", QSM_SHIM_MASKED, QSM_SHIM_MASK);

    pthread_mutex_lock(&g_qsm_lock);
    g_qsm_managed_ok = ok ? 1 : 0;
    g_qsm_ownership_ok = 0;
    wipe_bytes(g_qsm_session_hash, sizeof g_qsm_session_hash);
    pthread_mutex_unlock(&g_qsm_lock);
    return ok;
}

/* ------------------------------------------------------------------ icalls */

static uint32_t qsm_native_verify_anchor(const uint8_t *shim32, uint32_t nonce)
{
    if (!shim32) return 0u;

    pthread_mutex_lock(&g_qsm_lock);
    int managed_ok = g_qsm_managed_ok;
    pthread_mutex_unlock(&g_qsm_lock);
    if (!managed_ok) return 0u;

    uint8_t ws[32];
    unmask32(ws, QSM_SHIM_MASKED, QSM_SHIM_MASK);

    uint32_t res = 0u;
    if (ct_equal32(shim32, ws))
        res = mix_anchor_response(nonce, ws);

    wipe_bytes(ws, sizeof ws);
    return res;
}

static uint32_t qsm_native_commit_ownership(const uint8_t *ticket, int32_t ticket_len,
                                            uint64_t steam_id, uint32_t app_id, uint32_t nonce)
{
    if (!ticket || ticket_len < 32 || ticket_len > 65536) return 0u;
    if (app_id != (uint32_t)QSM_STEAM_APPID) return 0u;
    /* Standard Steam individual user SteamID64: universe 1, type 1, instance 1 */
    if (steam_id < 0x0110000100000001ULL || (steam_id >> 52) != 0x011ULL) return 0u;

    /* Reject trivial zeroed or single-byte dummy buffers */
    uint8_t seen[32] = {0};
    int distinct = 0;
    for (int32_t i = 0; i < ticket_len && distinct < 8; i++) {
        uint8_t b = ticket[i];
        uint8_t bit = (uint8_t)(1u << (b & 7u));
        if (!(seen[b >> 3] & bit)) {
            seen[b >> 3] |= bit;
            distinct++;
        }
    }
    if (distinct < 8) return 0u;

    uint8_t id_le[8], app_le[4], session[32];
    put_le64(id_le, steam_id);
    put_le32(app_le, app_id);
    qsm_sha256_ctx ctx;
    sha256_init(&ctx);
    sha256_update(&ctx, ticket, (size_t)ticket_len);
    sha256_update(&ctx, id_le, sizeof id_le);
    sha256_update(&ctx, app_le, sizeof app_le);
    sha256_final(&ctx, session);

    uint8_t ws[32];
    uint32_t res = 0u;
    pthread_mutex_lock(&g_qsm_lock);
    if (g_qsm_managed_ok) {
        memcpy(g_qsm_session_hash, session, 32);
        g_qsm_ownership_ok = 1;
        unmask32(ws, QSM_SHIM_MASKED, QSM_SHIM_MASK);
        res = mix_session_response(nonce, g_qsm_session_hash, ws);
        wipe_bytes(ws, sizeof ws);
    }
    pthread_mutex_unlock(&g_qsm_lock);
    wipe_bytes(session, sizeof session);
    return res;
}

static void qsm_native_revoke_ownership(void)
{
    pthread_mutex_lock(&g_qsm_lock);
    g_qsm_ownership_ok = 0;
    wipe_bytes(g_qsm_session_hash, sizeof g_qsm_session_hash);
    pthread_mutex_unlock(&g_qsm_lock);
}

static uint32_t qsm_native_gate_probe(uint32_t nonce)
{
    uint8_t session[32], ws[32];
    int ok = 0;
    pthread_mutex_lock(&g_qsm_lock);
    if (g_qsm_managed_ok && g_qsm_ownership_ok) {
        memcpy(session, g_qsm_session_hash, 32);
        ok = 1;
    }
    pthread_mutex_unlock(&g_qsm_lock);
    if (!ok) return 0u;

    unmask32(ws, QSM_SHIM_MASKED, QSM_SHIM_MASK);
    uint32_t res = mix_session_response(nonce, session, ws);
    wipe_bytes(session, sizeof session);
    wipe_bytes(ws, sizeof ws);
    return res;
}

void qsm_bridge_register_icalls(qsm_add_icall_fn add_icall)
{
    if (!add_icall) return;
    add_icall("QuasimorphDroid.RuntimeProfile::NativeVerifyAnchor", (const void *)qsm_native_verify_anchor);
    add_icall("QuasimorphDroid.SteamAuth::NativeCommitOwnership", (const void *)qsm_native_commit_ownership);
    add_icall("QuasimorphDroid.SteamAuth::NativeRevokeOwnership", (const void *)qsm_native_revoke_ownership);
    add_icall("QuasimorphDroid.SteamAuth::NativeGateProbe", (const void *)qsm_native_gate_probe);
}
