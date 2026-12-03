/*
 * Nintendo GameCube / Wii / Wii U 4-bit DSP-ADPCM (GCADPCM) encoder
 * matching Wii U Unity 5.6.5p4 FMOD FSB5 mode=6 (FMOD_SOUND_FORMAT_GCADPCM)
 * and 120 MHz Latte AX hardware DSP voice playback.
 *
 * Binary format verified directly against title/code/Unity-master.rpx:
 *   - FMOD::SampleWiiU::init (0x042c71a4): accepts FMOD_SOUND_FORMAT_GCADPCM == 6
 *   - FMOD::CodecFSB5::openInternal (0x04608ea8): FSB5_CHUNK_DSPCOEFF (type 7)
 *     size MUST equal 46 * channels bytes, stored BIG-ENDIAN (no byte-swap).
 *   - FMOD::ChannelWiiU::alloc (0x0465c714): passes chunk+ch*46 to AXSetVoiceAdpcm
 *     (40 bytes: a[8][2], gain, pred_scale, yn1, yn2) and chunk+ch*46+40 to
 *     AXSetVoiceAdpcmLoop (6 bytes: loop_pred_scale, loop_yn1, loop_yn2).
 *   - FMOD::Sample::unlock (0x04650a20): de-interleaves multi-channel GCADPCM
 *     payload in 2-byte (16-bit) units across channels.
 *   - FMOD::SoundI::getBytesFromSamples (0x0460770c):
 *     bytes = ((num_samples + 13) / 14) * 8 * channels.
 *
 * Usage:
 *   gcadpcm_enc <input.wav> <out_coeff.bin> <out_data.bin> [--verify]
 *
 * Input:  Uncompressed 16-bit signed LE PCM WAV, 1 or 2 channels.
 * Output:
 *   out_coeff.bin : 46 * channels bytes (big-endian AXPBADPCM + AXPBADPCMLOOP per ch)
 *   out_data.bin  : ((num_samples + 13) / 14) * 8 * channels bytes
 *                   (mono: sequential 8-byte frames; stereo: 2-byte interleaved),
 *                   zero-padded to a 32-byte multiple.
 */

#include <math.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

typedef struct {
    double r0;
    double r1;
    double r2;
} AutoCorr2;

typedef struct {
    double a1;
    double a2;
    int16_t c1;
    int16_t c2;
} LpcPred;

static inline uint16_t get_u16_le(const uint8_t *p) {
    return (uint16_t)p[0] | ((uint16_t)p[1] << 8);
}

static inline uint32_t get_u32_le(const uint8_t *p) {
    return (uint32_t)p[0] | ((uint32_t)p[1] << 8) |
           ((uint32_t)p[2] << 16) | ((uint32_t)p[3] << 24);
}

static inline void put_u16_be(uint8_t *p, uint16_t v) {
    p[0] = (uint8_t)((v >> 8) & 0xFF);
    p[1] = (uint8_t)(v & 0xFF);
}

static inline void put_s16_be(uint8_t *p, int16_t v) {
    put_u16_be(p, (uint16_t)v);
}

static inline int16_t clamp_s16(int32_t v) {
    if (v > 32767) return 32767;
    if (v < -32768) return -32768;
    return (int16_t)v;
}

/* Solve 2nd-order Levinson-Durbin from Toeplitz autocorrelation (r0, r1, r2).
 * Produces stable IIR predictor: x_hat[n] = -a1*x[n-1] - a2*x[n-2]
 * with Nintendo fixed-point coefficients c1 = round(-a1*2048), c2 = round(-a2*2048).
 */
static void solve_lpc2(double r0, double r1, double r2, LpcPred *out) {
    if (r0 <= 1e-9) {
        out->a1 = 0.0;
        out->a2 = 0.0;
        out->c1 = 0;
        out->c2 = 0;
        return;
    }
    double k1 = -r1 / r0;
    if (k1 > 0.99) k1 = 0.99;
    if (k1 < -0.99) k1 = -0.99;

    double e1 = r0 * (1.0 - k1 * k1);
    double k2 = 0.0;
    if (e1 > 1e-9) {
        k2 = -(r2 + k1 * r1) / e1;
        if (k2 > 0.99) k2 = 0.99;
        if (k2 < -0.99) k2 = -0.99;
    }

    double a1 = k1 + k2 * k1;
    double a2 = k2;
    out->a1 = a1;
    out->a2 = a2;

    int32_t ic1 = (int32_t)llround(-a1 * 2048.0);
    int32_t ic2 = (int32_t)llround(-a2 * 2048.0);
    out->c1 = clamp_s16(ic1);
    out->c2 = clamp_s16(ic2);
}

/* Exact prediction residual energy for frame autocorrelation (r0, r1, r2)
 * under LPC predictor e[n] = x[n] + a1*x[n-1] + a2*x[n-2].
 */
static inline double lpc_error(const AutoCorr2 *ac, const LpcPred *p) {
    double a1 = p->a1;
    double a2 = p->a2;
    return ac->r0 * (1.0 + a1 * a1 + a2 * a2) +
           2.0 * ac->r1 * (a1 + a1 * a2) +
           2.0 * ac->r2 * a2;
}

/* Default fallback predictors (scaled by 2048) for silent/tiny clips. */
static const int16_t kFallbackCoefs[8][2] = {
    {    0,     0 },
    { 2048,     0 },
    { 3072, -1024 },
    { 3584, -1536 },
    { 3840, -1792 },
    { 2560, -1024 },
    { 1536,  -512 },
    { 3328, -1408 },
};

/* Compute 8 optimal Nintendo DSP-ADPCM LPC predictor pairs via
 * autocorrelation + Levinson-Durbin + LBG (k-means / Lloyd) clustering.
 */
static void compute_channel_coefs(const int16_t *pcm, uint32_t num_samples, int16_t coefs[8][2]) {
    uint32_t num_frames = (num_samples + 13) / 14;
    if (num_frames == 0) {
        memcpy(coefs, kFallbackCoefs, sizeof(kFallbackCoefs));
        return;
    }

    AutoCorr2 *frames = (AutoCorr2 *)malloc(num_frames * sizeof(AutoCorr2));
    if (!frames) {
        fprintf(stderr, "OOM allocating autocorrelation table\n");
        exit(1);
    }

    uint32_t active = 0;
    for (uint32_t f = 0; f < num_frames; f++) {
        double r0 = 0.0, r1 = 0.0, r2 = 0.0;
        int64_t base = (int64_t)f * 14;
        for (int j = 0; j < 14; j++) {
            int64_t idx = base + j;
            if (idx >= (int64_t)num_samples) break;
            double x0 = (double)pcm[idx];
            double x1 = (idx >= 1) ? (double)pcm[idx - 1] : 0.0;
            double x2 = (idx >= 2) ? (double)pcm[idx - 2] : 0.0;
            r0 += x0 * x0;
            r1 += x0 * x1;
            r2 += x0 * x2;
        }
        if (r0 > 10.0) {
            frames[active].r0 = r0;
            frames[active].r1 = r1;
            frames[active].r2 = r2;
            active++;
        }
    }

    if (active < 8) {
        memcpy(coefs, kFallbackCoefs, sizeof(kFallbackCoefs));
        if (active > 0) {
            /* Replace first slot with global optimal LPC if any signal exists */
            double s0 = 0.0, s1 = 0.0, s2 = 0.0;
            for (uint32_t i = 0; i < active; i++) {
                s0 += frames[i].r0;
                s1 += frames[i].r1;
                s2 += frames[i].r2;
            }
            LpcPred p;
            solve_lpc2(s0, s1, s2, &p);
            coefs[0][0] = p.c1;
            coefs[0][1] = p.c2;
        }
        free(frames);
        return;
    }

    /* Subsample frames if huge clip (> 65536 active frames) to keep clustering instant */
    uint32_t stride = 1;
    if (active > 65536) {
        stride = active / 65536;
        if (stride < 1) stride = 1;
    }

    LpcPred cb[8];
    int k_cur = 1;

    /* Initial centroid over all active frames */
    {
        double s0 = 0.0, s1 = 0.0, s2 = 0.0;
        for (uint32_t i = 0; i < active; i += stride) {
            s0 += frames[i].r0;
            s1 += frames[i].r1;
            s2 += frames[i].r2;
        }
        solve_lpc2(s0, s1, s2, &cb[0]);
    }

    /* LBG splitting: 1 -> 2 -> 4 -> 8 */
    for (int split = 0; split < 3; split++) {
        for (int k = 0; k < k_cur; k++) {
            cb[k + k_cur] = cb[k];
            double eps = 0.015;
            cb[k].a1 -= eps;
            cb[k + k_cur].a1 += eps;
            cb[k].a2 += eps * 0.5;
            cb[k + k_cur].a2 -= eps * 0.5;
        }
        k_cur *= 2;

        int iters = (k_cur == 8) ? 8 : 4;
        for (int it = 0; it < iters; it++) {
            double sum_r0[8] = {0}, sum_r1[8] = {0}, sum_r2[8] = {0};
            uint32_t cnt[8] = {0};
            double worst_err = -1.0;
            uint32_t worst_idx = 0;

            for (uint32_t i = 0; i < active; i += stride) {
                int best_k = 0;
                double best_e = lpc_error(&frames[i], &cb[0]);
                for (int k = 1; k < k_cur; k++) {
                    double e = lpc_error(&frames[i], &cb[k]);
                    if (e < best_e) {
                        best_e = e;
                        best_k = k;
                    }
                }
                sum_r0[best_k] += frames[i].r0;
                sum_r1[best_k] += frames[i].r1;
                sum_r2[best_k] += frames[i].r2;
                cnt[best_k]++;
                if (best_e > worst_err) {
                    worst_err = best_e;
                    worst_idx = i;
                }
            }

            for (int k = 0; k < k_cur; k++) {
                if (cnt[k] > 0 && sum_r0[k] > 1e-9) {
                    solve_lpc2(sum_r0[k], sum_r1[k], sum_r2[k], &cb[k]);
                } else {
                    /* Re-seed empty cluster from highest-error frame */
                    solve_lpc2(frames[worst_idx].r0, frames[worst_idx].r1, frames[worst_idx].r2, &cb[k]);
                }
            }
        }
    }

    for (int k = 0; k < 8; k++) {
        coefs[k][0] = cb[k].c1;
        coefs[k][1] = cb[k].c2;
    }

    free(frames);
}

/* Closed-loop encode one 14-sample frame for a specific (pred_idx, scale).
 * Returns sum of squared errors over the valid samples (0..valid_samples-1).
 */
static inline double try_encode_frame(
    const int16_t *frame_pcm,
    int valid_samples,
    int16_t c1,
    int16_t c2,
    int scale,
    int16_t yn1_in,
    int16_t yn2_in,
    uint8_t out_nibs[14],
    int16_t *out_yn1,
    int16_t *out_yn2,
    int *out_overflow
) {
    int32_t step_fp = 2048 << scale; /* 1 << (scale + 11) */
    int32_t half_step = step_fp >> 1;
    int16_t h1 = yn1_in;
    int16_t h2 = yn2_in;
    double mse = 0.0;
    int overflow = 0;

    for (int j = 0; j < 14; j++) {
        int32_t target = (j < valid_samples) ? (int32_t)frame_pcm[j] : 0;
        int32_t pred_fp = (int32_t)c1 * (int32_t)h1 + (int32_t)c2 * (int32_t)h2;
        int32_t diff_fp = (target << 11) - pred_fp;

        int32_t nib;
        if (diff_fp >= 0) {
            nib = (diff_fp + half_step) / step_fp;
        } else {
            nib = -((-diff_fp + half_step) / step_fp);
        }

        if (nib > 7) {
            nib = 7;
            overflow = 1;
        } else if (nib < -8) {
            nib = -8;
            overflow = 1;
        }

        /* Exact Wii U AX hardware DSP decode step */
        int32_t dec = (nib * step_fp + 1024 + pred_fp) >> 11;
        if (dec > 32767) dec = 32767;
        else if (dec < -32768) dec = -32768;

        if (j < valid_samples) {
            double d = (double)(target - dec);
            mse += d * d;
        }

        h2 = h1;
        h1 = (int16_t)dec;
        out_nibs[j] = (uint8_t)(nib & 0xF);
    }

    *out_yn1 = h1;
    *out_yn2 = h2;
    *out_overflow = overflow;
    return mse;
}

/* Encode one mono channel into raw 8-byte Nintendo DSP-ADPCM frames. */
static void encode_channel(
    const int16_t *pcm,
    uint32_t num_samples,
    const int16_t coefs[8][2],
    uint8_t *out_frames,
    uint8_t *out_first_ps
) {
    uint32_t num_frames = (num_samples + 13) / 14;
    int16_t yn1 = 0, yn2 = 0;

    for (uint32_t f = 0; f < num_frames; f++) {
        uint32_t base = f * 14;
        int valid = (num_samples - base >= 14) ? 14 : (int)(num_samples - base);
        const int16_t *fpcm = pcm + base;

        double best_mse = 1e300;
        int best_p = 0;
        int best_scale = 0;
        uint8_t best_nibs[14] = {0};
        int16_t best_h1 = 0, best_h2 = 0;

        for (int p = 0; p < 8; p++) {
            int16_t c1 = coefs[p][0];
            int16_t c2 = coefs[p][1];

            /* Estimate initial scale from open-loop residual */
            int32_t max_pos = 0;
            int32_t max_neg = 0;
            int16_t ph1 = yn1, ph2 = yn2;
            for (int j = 0; j < valid; j++) {
                int32_t pred = ((int32_t)c1 * ph1 + (int32_t)c2 * ph2 + 1024) >> 11;
                int32_t err = (int32_t)fpcm[j] - pred;
                if (err > max_pos) max_pos = err;
                if (-err > max_neg) max_neg = -err;
                ph2 = ph1;
                ph1 = fpcm[j];
            }

            int est_scale = 0;
            while (est_scale < 12 && (max_pos > (7 << est_scale) || max_neg > (8 << est_scale))) {
                est_scale++;
            }

            /* Search around est_scale for true closed-loop minimum MSE */
            int s_lo = (est_scale > 0) ? (est_scale - 1) : 0;
            int s_hi = (est_scale < 12) ? (est_scale + 1) : 12;

            for (int s = s_lo; s <= 12; s++) {
                uint8_t nibs[14];
                int16_t h1 = 0, h2 = 0;
                int ovf = 0;
                double mse = try_encode_frame(fpcm, valid, c1, c2, s, yn1, yn2, nibs, &h1, &h2, &ovf);
                if (mse < best_mse) {
                    best_mse = mse;
                    best_p = p;
                    best_scale = s;
                    memcpy(best_nibs, nibs, 14);
                    best_h1 = h1;
                    best_h2 = h2;
                }
                if (s >= s_hi && !ovf) {
                    break;
                }
            }
        }

        uint8_t *dst = out_frames + (size_t)f * 8;
        uint8_t ps = (uint8_t)(((best_p & 7) << 4) | (best_scale & 0xF));
        if (f == 0) {
            *out_first_ps = ps;
        }
        dst[0] = ps;
        for (int j = 0; j < 7; j++) {
            dst[1 + j] = (uint8_t)((best_nibs[2 * j] << 4) | (best_nibs[2 * j + 1] & 0xF));
        }
        yn1 = best_h1;
        yn2 = best_h2;
    }

    if (num_frames == 0) {
        *out_first_ps = 0;
    }
}

/* Exact Wii U AX hardware DSP decoder for built-in --verify self-test. */
static void decode_channel(
    const uint8_t *frames,
    uint32_t num_samples,
    const uint8_t coeff_block[46],
    int16_t *out_pcm
) {
    int16_t coefs[8][2];
    for (int i = 0; i < 8; i++) {
        uint16_t u1 = ((uint16_t)coeff_block[i * 4 + 0] << 8) | coeff_block[i * 4 + 1];
        uint16_t u2 = ((uint16_t)coeff_block[i * 4 + 2] << 8) | coeff_block[i * 4 + 3];
        coefs[i][0] = (int16_t)u1;
        coefs[i][1] = (int16_t)u2;
    }
    int16_t h1 = (int16_t)(((uint16_t)coeff_block[36] << 8) | coeff_block[37]);
    int16_t h2 = (int16_t)(((uint16_t)coeff_block[38] << 8) | coeff_block[39]);

    uint32_t num_frames = (num_samples + 13) / 14;
    uint32_t out_idx = 0;
    for (uint32_t f = 0; f < num_frames; f++) {
        const uint8_t *src = frames + (size_t)f * 8;
        uint8_t hdr = src[0];
        int pred = (hdr >> 4) & 7;
        int scale = hdr & 0xF;
        int16_t c1 = coefs[pred][0];
        int16_t c2 = coefs[pred][1];
        int32_t step_fp = 2048 << scale;

        for (int j = 0; j < 14 && out_idx < num_samples; j++) {
            uint8_t b = src[1 + (j >> 1)];
            int32_t nib = (j & 1) == 0 ? ((b >> 4) & 0xF) : (b & 0xF);
            if (nib >= 8) nib -= 16;
            int32_t s = (nib * step_fp + 1024 + (int32_t)c1 * h1 + (int32_t)c2 * h2) >> 11;
            int16_t s16 = clamp_s16(s);
            out_pcm[out_idx++] = s16;
            h2 = h1;
            h1 = s16;
        }
    }
}

int main(int argc, char **argv) {
    if (argc < 4) {
        fprintf(stderr, "Usage: %s <in.wav> <out_coeff.bin> <out_data.bin> [--verify]\n", argv[0]);
        return 1;
    }
    int verify = (argc >= 5 && strcmp(argv[4], "--verify") == 0);

    FILE *fin = fopen(argv[1], "rb");
    if (!fin) {
        perror("fopen input wav");
        return 1;
    }
    fseek(fin, 0, SEEK_END);
    long fsz = ftell(fin);
    fseek(fin, 0, SEEK_SET);
    if (fsz < 44) {
        fprintf(stderr, "WAV too small: %ld\n", fsz);
        fclose(fin);
        return 1;
    }
    uint8_t *wav = (uint8_t *)malloc((size_t)fsz);
    if (!wav || (long)fread(wav, 1, (size_t)fsz, fin) != fsz) {
        fprintf(stderr, "Failed to read WAV\n");
        fclose(fin);
        free(wav);
        return 1;
    }
    fclose(fin);

    if (memcmp(wav, "RIFF", 4) != 0 || memcmp(wav + 8, "WAVE", 4) != 0) {
        fprintf(stderr, "Not a RIFF WAVE file\n");
        free(wav);
        return 1;
    }

    uint16_t audio_fmt = 0, channels = 0, bits = 0;
    uint32_t sample_rate = 0;
    const uint8_t *pcm_bytes = NULL;
    uint32_t pcm_size = 0;

    size_t pos = 12;
    while (pos + 8 <= (size_t)fsz) {
        const uint8_t *cid = wav + pos;
        uint32_t csz = get_u32_le(wav + pos + 4);
        if (memcmp(cid, "fmt ", 4) == 0 && csz >= 16 && pos + 8 + csz <= (size_t)fsz) {
            audio_fmt = get_u16_le(wav + pos + 8);
            channels = get_u16_le(wav + pos + 10);
            sample_rate = get_u32_le(wav + pos + 12);
            bits = get_u16_le(wav + pos + 22);
        } else if (memcmp(cid, "data", 4) == 0) {
            pcm_bytes = wav + pos + 8;
            size_t avail = (size_t)fsz - (pos + 8);
            pcm_size = (csz <= avail) ? csz : (uint32_t)avail;
            break;
        }
        pos += 8 + (size_t)csz + (csz & 1);
    }

    if (audio_fmt != 1 || bits != 16 || (channels != 1 && channels != 2) || !pcm_bytes) {
        fprintf(stderr, "Unsupported WAV: fmt=%u ch=%u bits=%u sr=%u\n",
                audio_fmt, channels, bits, sample_rate);
        free(wav);
        return 1;
    }

    uint32_t num_samples = pcm_size / (2u * channels);
    if (num_samples == 0) num_samples = 1;
    uint32_t num_frames = (num_samples + 13) / 14;
    size_t ch_bytes = (size_t)num_frames * 8;

    /* De-interleave input PCM16 LE per channel */
    int16_t *ch_pcm[2] = {NULL, NULL};
    uint8_t *ch_enc[2] = {NULL, NULL};
    uint8_t coeff_buf[92];
    memset(coeff_buf, 0, sizeof(coeff_buf));

    for (uint16_t c = 0; c < channels; c++) {
        ch_pcm[c] = (int16_t *)calloc(num_samples, sizeof(int16_t));
        ch_enc[c] = (uint8_t *)calloc(ch_bytes, 1);
        if (!ch_pcm[c] || !ch_enc[c]) {
            fprintf(stderr, "OOM allocating channel buffers\n");
            return 1;
        }
        uint32_t real_samples = pcm_size / (2u * channels);
        for (uint32_t i = 0; i < real_samples; i++) {
            size_t off = ((size_t)i * channels + c) * 2;
            ch_pcm[c][i] = (int16_t)get_u16_le(pcm_bytes + off);
        }

        int16_t coefs[8][2];
        compute_channel_coefs(ch_pcm[c], num_samples, coefs);

        uint8_t first_ps = 0;
        encode_channel(ch_pcm[c], num_samples, coefs, ch_enc[c], &first_ps);

        /* Pack 46-byte big-endian FSB5_CHUNK_DSPCOEFF entry:
         *   [0..31]  a[8][2] (16 x int16 BE)
         *   [32..33] gain = 0 (u16 BE)
         *   [34..35] pred_scale = first_ps (u16 BE)
         *   [36..37] yn1 = 0 (s16 BE)
         *   [38..39] yn2 = 0 (s16 BE)
         *   [40..41] loop_pred_scale = first_ps (u16 BE)
         *   [42..43] loop_yn1 = 0 (s16 BE)
         *   [44..45] loop_yn2 = 0 (s16 BE)
         */
        uint8_t *cb = coeff_buf + (size_t)c * 46;
        for (int k = 0; k < 8; k++) {
            put_s16_be(cb + k * 4 + 0, coefs[k][0]);
            put_s16_be(cb + k * 4 + 2, coefs[k][1]);
        }
        put_u16_be(cb + 32, 0);
        put_u16_be(cb + 34, (uint16_t)first_ps);
        put_s16_be(cb + 36, 0);
        put_s16_be(cb + 38, 0);
        put_u16_be(cb + 40, (uint16_t)first_ps);
        put_s16_be(cb + 42, 0);
        put_s16_be(cb + 44, 0);
    }

    /* Assemble final payload:
     *   Mono:   raw sequential frames (ch_bytes)
     *   Stereo: 2-byte (16-bit) interleaved [L0 L1 R0 R1 L2 L3 R2 R3 ...]
     * Zero-padded to 32-byte alignment.
     */
    size_t raw_payload_sz = ch_bytes * channels;
    size_t padded_payload_sz = (raw_payload_sz + 31) & ~(size_t)31;
    uint8_t *payload = (uint8_t *)calloc(padded_payload_sz, 1);
    if (!payload) {
        fprintf(stderr, "OOM allocating payload\n");
        return 1;
    }

    if (channels == 1) {
        memcpy(payload, ch_enc[0], ch_bytes);
    } else {
        /* 2-byte interleave matching FMOD::Sample::unlock (0x04650a20) */
        size_t words = ch_bytes / 2;
        for (size_t w = 0; w < words; w++) {
            payload[w * 4 + 0] = ch_enc[0][w * 2 + 0];
            payload[w * 4 + 1] = ch_enc[0][w * 2 + 1];
            payload[w * 4 + 2] = ch_enc[1][w * 2 + 0];
            payload[w * 4 + 3] = ch_enc[1][w * 2 + 1];
        }
    }

    /* Write out_coeff.bin */
    FILE *fc = fopen(argv[2], "wb");
    if (!fc) { perror("fopen out_coeff"); return 1; }
    if (fwrite(coeff_buf, 1, (size_t)channels * 46, fc) != (size_t)channels * 46) {
        fprintf(stderr, "Failed writing coeff\n");
        return 1;
    }
    fclose(fc);

    /* Write out_data.bin */
    FILE *fd = fopen(argv[3], "wb");
    if (!fd) { perror("fopen out_data"); return 1; }
    if (fwrite(payload, 1, padded_payload_sz, fd) != padded_payload_sz) {
        fprintf(stderr, "Failed writing data\n");
        return 1;
    }
    fclose(fd);

    if (verify) {
        /* De-interleave from final payload exactly like FMOD::Sample::unlock and decode */
        for (uint16_t c = 0; c < channels; c++) {
            uint8_t *deint = (uint8_t *)malloc(ch_bytes);
            int16_t *dec = (int16_t *)malloc(num_samples * sizeof(int16_t));
            if (channels == 1) {
                memcpy(deint, payload, ch_bytes);
            } else {
                size_t words = ch_bytes / 2;
                for (size_t w = 0; w < words; w++) {
                    deint[w * 2 + 0] = payload[w * 4 + c * 2 + 0];
                    deint[w * 2 + 1] = payload[w * 4 + c * 2 + 1];
                }
            }
            decode_channel(deint, num_samples, coeff_buf + c * 46, dec);

            double sig_p = 0.0, err_p = 0.0;
            int32_t max_e = 0;
            for (uint32_t i = 0; i < num_samples; i++) {
                double s = (double)ch_pcm[c][i];
                double e = s - (double)dec[i];
                sig_p += s * s;
                err_p += e * e;
                int32_t ae = abs((int32_t)ch_pcm[c][i] - (int32_t)dec[i]);
                if (ae > max_e) max_e = ae;
            }
            double snr = (err_p > 0.0 && sig_p > 0.0) ? (10.0 * log10(sig_p / err_p)) : 99.9;
            printf("GCADPCM verify ch%u: samples=%u frames=%u sr=%uHz SNR=%.2f dB max_err=%d (payload=%zuB)\n",
                   c, num_samples, num_frames, sample_rate, snr, max_e, padded_payload_sz);
            free(deint);
            free(dec);
        }
    }

    free(payload);
    for (uint16_t c = 0; c < channels; c++) {
        free(ch_pcm[c]);
        free(ch_enc[c]);
    }
    free(wav);
    return 0;
}
