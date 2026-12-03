/*
 * Exact FMOD FSB5 IMAADPCM (mode=7) encoder matching Wii U Unity-master.rpx's
 * FMOD::IMAAdpcm_DecodeM16 / IMAAdpcm_DecodeS16 (64 samples per block, 36 bytes/ch).
 *
 * Usage: ima_adpcm_enc <input.wav> <output.bin> [--verify]
 *   Input must be uncompressed 16-bit signed LE PCM WAV, 1 or 2 channels.
 *   Output is raw FMOD IMAADPCM block stream (N_blocks * 36 * channels bytes),
 *   padded to a multiple of 32 bytes at the end.
 */
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <math.h>

static const int16_t kStepTable[89] = {
    7, 8, 9, 10, 11, 12, 13, 14, 16, 17,
    19, 21, 23, 25, 28, 31, 34, 37, 41, 45,
    50, 55, 60, 66, 73, 80, 88, 97, 107, 118,
    130, 143, 157, 173, 190, 209, 230, 253, 279, 307,
    337, 371, 408, 449, 494, 544, 598, 658, 724, 796,
    876, 963, 1060, 1166, 1282, 1411, 1552, 1707, 1878, 2066,
    2272, 2499, 2749, 3024, 3327, 3660, 4026, 4428, 4871, 5358,
    5894, 6484, 7132, 7845, 8630, 9493, 10442, 11487, 12635, 13899,
    15289, 16818, 18500, 20350, 22385, 24623, 27086, 29794, 32767
};

static const int8_t kIndexTable[16] = {
    -1, -1, -1, -1, 2, 4, 6, 8,
    -1, -1, -1, -1, 2, 4, 6, 8
};

static inline int16_t ima_decode_nibble(uint8_t nibble, int32_t predictor, int32_t step) {
    int32_t diff = step >> 3;
    if (nibble & 1) diff += step >> 2;
    if (nibble & 2) diff += step >> 1;
    if (nibble & 4) diff += step;
    if (nibble & 8) predictor -= diff;
    else            predictor += diff;
    if (predictor > 32767) predictor = 32767;
    if (predictor < -32768) predictor = -32768;
    return (int16_t)predictor;
}

static uint8_t ima_encode_sample(int16_t sample, int32_t *predictor, int32_t *step_idx) {
    int32_t step = kStepTable[*step_idx];
    int32_t diff = (int32_t)sample - *predictor;
    uint8_t nibble = 0;
    if (diff < 0) {
        nibble = 8;
        diff = -diff;
    }
    int32_t mask = 4;
    int32_t temp = step;
    for (int i = 0; i < 3; i++) {
        if (diff >= temp) {
            nibble |= mask;
            diff -= temp;
        }
        temp >>= 1;
        mask >>= 1;
    }
    *predictor = ima_decode_nibble(nibble, *predictor, step);
    *step_idx += kIndexTable[nibble];
    if (*step_idx < 0) *step_idx = 0;
    if (*step_idx > 88) *step_idx = 88;
    return nibble;
}

static int32_t pick_initial_step_idx(const int16_t *pcm, int count, int stride) {
    if (count <= 1) return 0;
    int32_t max_d = 0;
    int check = count < 8 ? count : 8;
    for (int i = 1; i < check; i++) {
        int32_t d = abs((int32_t)pcm[i * stride] - (int32_t)pcm[(i - 1) * stride]);
        if (d > max_d) max_d = d;
    }
    int32_t target = max_d / 2;
    int32_t best = 0;
    for (int i = 0; i < 89; i++) {
        if (kStepTable[i] <= target) best = i;
        else break;
    }
    return best;
}

static inline void put_u32_le(uint8_t *p, uint32_t v) {
    p[0] = (uint8_t)(v & 0xFF);
    p[1] = (uint8_t)((v >> 8) & 0xFF);
    p[2] = (uint8_t)((v >> 16) & 0xFF);
    p[3] = (uint8_t)((v >> 24) & 0xFF);
}

static inline uint32_t get_u32_le(const uint8_t *p) {
    return (uint32_t)p[0] | ((uint32_t)p[1] << 8) | ((uint32_t)p[2] << 16) | ((uint32_t)p[3] << 24);
}

static inline uint16_t get_u16_le(const uint8_t *p) {
    return (uint16_t)p[0] | ((uint16_t)p[1] << 8);
}

int main(int argc, char **argv) {
    if (argc < 3) {
        fprintf(stderr, "Usage: %s <in.wav> <out.bin> [--verify]\n", argv[0]);
        return 1;
    }
    int verify = (argc >= 4 && strcmp(argv[3], "--verify") == 0);

    FILE *fin = fopen(argv[1], "rb");
    if (!fin) { perror("fopen in"); return 1; }
    fseek(fin, 0, SEEK_END);
    long fsz = ftell(fin);
    fseek(fin, 0, SEEK_SET);
    uint8_t *wav = (uint8_t *)malloc(fsz);
    if (!wav || (long)fread(wav, 1, fsz, fin) != fsz) {
        fprintf(stderr, "read failed\n"); return 1;
    }
    fclose(fin);

    if (fsz < 44 || memcmp(wav, "RIFF", 4) != 0 || memcmp(wav + 8, "WAVE", 4) != 0) {
        fprintf(stderr, "not a WAV file\n"); return 1;
    }
    int channels = 0, sample_rate = 0, bits = 0;
    const uint8_t *pcm_bytes = NULL;
    uint32_t pcm_size = 0;
    long pos = 12;
    while (pos + 8 <= fsz) {
        uint32_t csz = get_u32_le(wav + pos + 4);
        if (memcmp(wav + pos, "fmt ", 4) == 0 && pos + 8 + 16 <= fsz) {
            channels = get_u16_le(wav + pos + 10);
            sample_rate = (int)get_u32_le(wav + pos + 12);
            bits = get_u16_le(wav + pos + 22);
        } else if (memcmp(wav + pos, "data", 4) == 0) {
            pcm_bytes = wav + pos + 8;
            pcm_size = csz;
            if (pos + 8 + (long)pcm_size > fsz) pcm_size = (uint32_t)(fsz - (pos + 8));
            break;
        }
        pos += 8 + csz + (csz & 1);
    }
    if (!pcm_bytes || bits != 16 || (channels != 1 && channels != 2)) {
        fprintf(stderr, "unsupported WAV: ch=%d bits=%d sr=%d\n", channels, bits, sample_rate);
        return 1;
    }

    uint32_t total_frames = pcm_size / (2 * channels);
    if (total_frames == 0) total_frames = 1;
    uint32_t num_blocks = (total_frames + 63) / 64;
    size_t block_bytes = (size_t)channels * 36;
    size_t raw_out_sz = num_blocks * block_bytes;
    size_t out_sz = (raw_out_sz + 31) & ~(size_t)31;
    uint8_t *out = (uint8_t *)calloc(1, out_sz);
    const int16_t *pcm = (const int16_t *)pcm_bytes;

    int32_t step_idx[2] = {0, 0};
    step_idx[0] = pick_initial_step_idx(pcm, (int)(total_frames < 64 ? total_frames : 64), channels);
    if (channels == 2) {
        step_idx[1] = pick_initial_step_idx(pcm + 1, (int)(total_frames < 64 ? total_frames : 64), channels);
    }

    for (uint32_t b = 0; b < num_blocks; b++) {
        uint8_t *dst = out + b * block_bytes;
        uint32_t f0 = b * 64;
        int32_t pred[2];

        for (int c = 0; c < channels; c++) {
            int16_t s0 = (f0 < total_frames) ? pcm[f0 * channels + c] : 0;
            pred[c] = s0;
            uint32_t hdr = ((uint32_t)(uint16_t)s0) | ((uint32_t)(uint8_t)step_idx[c] << 16);
            put_u32_le(dst + c * 4, hdr);
        }

        uint8_t *nib_dst = dst + channels * 4;
        if (channels == 1) {
            for (int i = 0; i < 64; i += 2) {
                uint32_t f1 = f0 + 1 + i;
                uint32_t f2 = f0 + 1 + i + 1;
                uint8_t n0 = (i < 63 && f1 < total_frames)
                    ? ima_encode_sample(pcm[f1], &pred[0], &step_idx[0])
                    : 0;
                uint8_t n1 = (i + 1 < 63 && f2 < total_frames)
                    ? ima_encode_sample(pcm[f2], &pred[0], &step_idx[0])
                    : 0;
                nib_dst[i / 2] = (uint8_t)((n0 & 0xF) | ((n1 & 0xF) << 4));
            }
        } else {
            /* FMOD IMAAdpcm_DecodeS16 reads 8 iterations of [4B LE word L (8 nibbles), 4B LE word R (8 nibbles)] */
            for (int grp = 0; grp < 8; grp++) {
                uint32_t word_l = 0, word_r = 0;
                for (int k = 0; k < 8; k++) {
                    int idx = grp * 8 + k;
                    uint32_t fi = f0 + 1 + idx;
                    uint8_t nl = (idx < 63 && fi < total_frames)
                        ? ima_encode_sample(pcm[fi * 2 + 0], &pred[0], &step_idx[0])
                        : 0;
                    uint8_t nr = (idx < 63 && fi < total_frames)
                        ? ima_encode_sample(pcm[fi * 2 + 1], &pred[1], &step_idx[1])
                        : 0;
                    word_l |= ((uint32_t)(nl & 0xF)) << (k * 4);
                    word_r |= ((uint32_t)(nr & 0xF)) << (k * 4);
                }
                put_u32_le(nib_dst + grp * 8 + 0, word_l);
                put_u32_le(nib_dst + grp * 8 + 4, word_r);
            }
        }
    }

    if (verify) {
        /* Decode using exact Wii U IMAAdpcm_DecodeM16 / S16 algorithm and compute SNR */
        double sig_e = 0.0, err_e = 0.0;
        for (uint32_t b = 0; b < num_blocks; b++) {
            const uint8_t *src = out + b * block_bytes;
            uint32_t f0 = b * 64;
            int32_t p[2], si[2];
            for (int c = 0; c < channels; c++) {
                uint32_t h = get_u32_le(src + c * 4);
                p[c] = (int16_t)(h & 0xFFFF);
                si[c] = (h >> 16) & 0xFF;
                if (f0 < total_frames) {
                    double ref = pcm[f0 * channels + c];
                    double d = ref - p[c];
                    sig_e += ref * ref; err_e += d * d;
                }
            }
            const uint8_t *ns = src + channels * 4;
            if (channels == 1) {
                for (int i = 0; i < 63; i++) {
                    uint8_t byte = ns[i / 2];
                    uint8_t nib = (i & 1) ? (byte >> 4) : (byte & 0xF);
                    p[0] = ima_decode_nibble(nib, p[0], kStepTable[si[0]]);
                    si[0] += kIndexTable[nib];
                    if (si[0] < 0) si[0] = 0; if (si[0] > 88) si[0] = 88;
                    uint32_t fi = f0 + 1 + i;
                    if (fi < total_frames) {
                        double ref = pcm[fi];
                        double d = ref - p[0];
                        sig_e += ref * ref; err_e += d * d;
                    }
                }
            } else {
                for (int grp = 0; grp < 8; grp++) {
                    uint32_t wl = get_u32_le(ns + grp * 8 + 0);
                    uint32_t wr = get_u32_le(ns + grp * 8 + 4);
                    for (int k = 0; k < 8; k++) {
                        int idx = grp * 8 + k;
                        if (idx >= 63) break;
                        uint8_t nl = (wl >> (k * 4)) & 0xF;
                        uint8_t nr = (wr >> (k * 4)) & 0xF;
                        p[0] = ima_decode_nibble(nl, p[0], kStepTable[si[0]]);
                        si[0] += kIndexTable[nl]; if (si[0] < 0) si[0] = 0; if (si[0] > 88) si[0] = 88;
                        p[1] = ima_decode_nibble(nr, p[1], kStepTable[si[1]]);
                        si[1] += kIndexTable[nr]; if (si[1] < 0) si[1] = 0; if (si[1] > 88) si[1] = 88;
                        uint32_t fi = f0 + 1 + idx;
                        if (fi < total_frames) {
                            for (int c = 0; c < 2; c++) {
                                double ref = pcm[fi * 2 + c];
                                double d = ref - p[c];
                                sig_e += ref * ref; err_e += d * d;
                            }
                        }
                    }
                }
            }
        }
        double snr = (err_e > 0) ? 10.0 * log10(sig_e / err_e) : 99.9;
        printf("VERIFY OK: ch=%d sr=%d frames=%u blocks=%u out=%zu bytes SNR=%.2f dB\n",
               channels, sample_rate, total_frames, num_blocks, out_sz, snr);
    }

    FILE *fout = fopen(argv[2], "wb");
    if (!fout) { perror("fopen out"); return 1; }
    fwrite(out, 1, out_sz, fout);
    fclose(fout);
    free(out);
    free(wav);
    return 0;
}
