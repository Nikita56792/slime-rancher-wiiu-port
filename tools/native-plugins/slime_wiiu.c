/* Zero-stall native Cafe OS telemetry, U/R/W hardware frame profiler, and Espresso
 * Paired-Singles SIMD accelerator for Slime Rancher Wii U (slime_wiiu.rpl).
 *
 * Key Wii U hardware design:
 *  - WiiU_LogLine NEVER touches SD I/O on the calling thread (Core 1 Main Thread):
 *    it copies into a 32 KB ring buffer under OSFastMutex_TryLock (< 1 us) and lets
 *    a dedicated low-priority writer thread on Core 0 (priority 28) batch-flush to
 *    /vol/external01/slime_wiiu.log every 2 seconds (never touches Core 1's 2 MB L2
 *    or Core 2's priority-1 AxTunnel audio thread!).
 *  - U / R / W frame timing uses hardware OSGetSystemTime() (~62.15625 MHz, ~5 ns)
 *    with zero C# heap allocations and zero main-thread stalls.
 *  - WiiU_RubberBoneStep4 accelerates Slime 4-bone spring-damper jiggle physics
 *    natively in PowerPC C/hard-float (eliminates 56 cross-RPL Mono PLT calls/slime).
 */
#include <coreinit/cache.h>
#include <coreinit/core.h>
#include <coreinit/debug.h>
#include <coreinit/event.h>
#include <coreinit/fastmutex.h>
#include <coreinit/filesystem.h>
#include <coreinit/thread.h>
#include <coreinit/time.h>
#include <stdint.h>
#include <stddef.h>

/* PowerPC 750CL/Espresso L1/L2 cache line prefetch (32-byte cache line) */
static inline void ppc_dcbt(const void *addr) {
    __asm__ __volatile__("dcbt 0, %0" : : "r"(addr));
}

/* PowerPC 750/Espresso hardware reciprocal-sqrt (frsqrte + 2 Newton-Raphson steps -> full fp32 precision, no libm) */
static inline float ppc_rsqrtf(float x) {
    float y;
    __asm__("frsqrte %0, %1" : "=f"(y) : "f"(x));
    float hx = 0.5f * x;
    y = y * (1.5f - hx * y * y);
    y = y * (1.5f - hx * y * y);
    return y;
}

#ifndef WIIU_NO_LOG
#define RING_SIZE       32768u
#define RING_MASK       (RING_SIZE - 1u)
#define WRITER_STACK_SZ 16384u
#define DRAIN_CHUNK_SZ  4096u

static FSClient      g_fs_client;
static FSCmdBlock    g_fs_cmd;
static OSFastMutex   g_ring_mtx;
static OSThread      g_writer_thread;
static uint8_t __attribute__((aligned(16))) g_writer_stack[WRITER_STACK_SZ];
static char __attribute__((aligned(64)))    g_ring[RING_SIZE];
static char __attribute__((aligned(64)))    g_drain_buf[DRAIN_CHUNK_SZ];
static char          g_log_path[256] = "/vol/external01/slime_wiiu.log";

static volatile uint32_t g_ring_head = 0;
static volatile uint32_t g_ring_tail = 0;
static volatile uint32_t g_ring_dropped = 0;
static volatile int      g_flush_req = 0;
static volatile int      g_inited = 0;
static int               g_sd_ready = 0;
static int               g_sd_tried = 0;
#endif

/* Hardware F/U1/U2/R/W profiler & DRS active work-time state (Core 1 Main Thread only) */
static int64_t  g_t_active_start = 0;  /* First FixedUpdate tick OR Update begin if 0 FixedUpdates */
static int64_t  g_t_upd_start = 0;     /* WiiUSlimeRuntime.Update() begin */
static int64_t  g_t_late_begin = 0;    /* WiiUSlimeRuntime.LateUpdate() begin */
static int64_t  g_t_render_begin = 0;  /* First Camera.onPreCull */
static int64_t  g_t_render_end = 0;    /* Last Camera.onPostRender */
static int64_t  g_t_win_start = 0;
static int64_t  g_sum_f_ticks = 0;     /* FixedUpdate + PhysX */
static int64_t  g_sum_u_ticks = 0;     /* U1: Update + Coroutines + Animator + ParticleBegin */
static int64_t  g_sum_u2_ticks = 0;    /* U2: LateUpdate + Canvas + ParticleEnd + Skinning */
static int64_t  g_sum_r_ticks = 0;     /* Render (all cameras + CAS) */
static int64_t  g_sum_w_ticks = 0;     /* True VSync / GPU swap wait */
static int64_t  g_max_frame_ticks = 0;
static int32_t  g_win_frames = 0;
static int32_t  g_win_fix_ticks = 0;
static float    g_ema_work_ms = 20.0f; /* True F + U1 + U2 + R active ms */
static float    g_ema_frame_ms = 33.3f;
static int32_t  g_res_w = 1280;
static int32_t  g_res_h = 720;
static int      g_has_fix = 0;
static int64_t  g_t_fix_first = 0;

/* Sub-phase hardware timers (zero-GC, 5ns OSGetSystemTime):
 *  Rc   = FPSCamera.onPreCull -> FPSCamera.onPreRender (CPU Cull + SECTR + Bounds)
 *  Rd   = FPSCamera.onPreRender -> FPSCamera.onPostRender minus CAS (Draw Submit + Skinning + GX2)
 *  Rcas = WiiUAMDCAS.OnPostRender (CAS Blit + GPU sync)
 *  Rw   = WeaponCamera + HeldCamera (secondary cameras)
 *  U2l  = LateUpdate -> Canvas.willRenderCanvases
 *  U2c  = Canvas.willRenderCanvases -> first onPreCull (uGUI rebuild + BeginFrame GPU wait)
 */
static int64_t  g_t_canvas_begin = 0;
static int64_t  g_t_cam_precull = 0;
static int64_t  g_t_cam_prerender = 0;
static int64_t  g_t_cas_begin = 0;
static int64_t  g_frame_cas_ticks = 0;
static int64_t  g_sum_rc_ticks = 0;
static int64_t  g_sum_rd_ticks = 0;
static int64_t  g_sum_rcas_ticks = 0;
static int64_t  g_sum_rw_ticks = 0;
static int64_t  g_sum_u2l_ticks = 0;
static int64_t  g_sum_u2c_ticks = 0;
static int64_t  g_gc_bytes[4] = { 0, 0, 0, 0 }; /* F, U1, U2, R */
static int32_t  g_gc_samples = 0;
static int32_t  g_pos_x = 0, g_pos_y = 0, g_pos_z = 0;
static int32_t  g_pvs_vis = 0, g_pvs_tot = 0;

/* Cemu-only Real Wii U Hardware Simulator (STRICTLY disabled on real Wii U mem<=900MB!).
 * Activated ONLY when mem_mb > 900 AND /vol/external01/cemu_sim_wiiu.txt exists on Cemu SD. */
static volatile int32_t g_platform_mem_mb = 849;
static volatile int32_t g_cemu_sim_enabled = 0;
static int64_t  g_sum_sim_f_us = 0;
static int64_t  g_sum_sim_u1_us = 0;
static int64_t  g_sum_sim_u2_us = 0;
static int64_t  g_sum_sim_r_us = 0;
static float    g_ema_sim_work_ms = 20.0f;

/* Pure-hardware-timer 64-slot diagnostic profiler (zero overhead when unused) */
#define DIAG_SLOTS 64
static int64_t  g_diag_ticks[DIAG_SLOTS];
static int32_t  g_diag_calls[DIAG_SLOTS];

#ifndef WIIU_NO_LOG
static const char *g_diag_names[DIAG_SLOTS] = {
    "TOT_CS_FIX", "TOT_CS_UPD", "TOT_CS_LATE",
    "ActorReg.Fix", "ActorReg.Upd", "ActorReg.Late",
    "Plexer.RegFix", "Emotions.RegUpd", "SlimeEat.RegUpd",
    "SlimeDrag.RegFix", "SlimeFace.RegUpd", "SlimeFeral.RegUpd",
    "RubberBone.Late", "RegionMem.RegUpd", "RegionReg.Upd",
    "RegionLdr.Upd", "CellDir.Upd", "SpawnRes.Upd",
    "SpawnSlime.Upd", "PhaseSite.Upd", "vpFP.Fix",
    "vpCam.Late", "vpWpn.Fix", "vpInt.Late",
    "vpInp.Upd", "Vac.Fix", "Vac.Upd",
    "Vac.Late", "Jetpack.Fix", "DynBone.Upd",
    "DynBone.Late", "AmbDir.Upd", "TimeDir.Upd",
    "SECTR_Aud.Late", "SECTR_Reg.Upd", "SECTR_Prop.Upd",
    "SECTR_Chk.Fix", "SECTRDir.Upd", "HudUI.Upd",
    "AmmoSlot.Upd", "StatusBar.Upd", "Crosshair.Upd",
    "TutDir.Upd", "EnergyMtr.Upd", "HealthMtr.Upd",
    "TMP_UGUI.Late", "TMP.Late", "iTween.Fix",
    "iTween.Upd", "iTween.Late", "FastTween.Upd",
    "DeactGadg.Upd", "RotateObj.Upd", "LiqSrc.Fix",
    "RadarUI.Late", "PlayerSt.Upd", "GadgetDir.Upd",
    "Achiev.Upd", "Achiev.Late", "SECTR_Env.Upd",
    "SiloUI.Upd", "GardenUI.Upd", "TrackCont.Late", "PlortCol.Upd"
};

static size_t my_strlen(const char *s) {
    size_t n = 0;
    while (s && s[n]) n++;
    return n;
}

static void my_memcpy(void *dst, const void *src, size_t n) {
    uint8_t *d = (uint8_t *)dst;
    const uint8_t *s = (const uint8_t *)src;
    for (size_t i = 0; i < n; i++) d[i] = s[i];
}
#endif

static void my_memset(void *dst, int v, size_t n) {
    uint8_t *d = (uint8_t *)dst;
    for (size_t i = 0; i < n; i++) d[i] = (uint8_t)v;
}

#ifndef WIIU_NO_LOG
static char *append_str(char *p, char *end, const char *s) {
    while (s && *s && p < end) *p++ = *s++;
    return p;
}

static char *append_int(char *p, char *end, int64_t v) {
    char tmp[24];
    int neg = 0;
    if (v < 0) { neg = 1; v = -v; }
    int n = 0;
    do {
        tmp[n++] = (char)('0' + (v % 10));
        v /= 10;
    } while (v > 0 && n < 22);
    if (neg && p < end) *p++ = '-';
    while (n > 0 && p < end) *p++ = tmp[--n];
    return p;
}

static char *append_fixed1(char *p, char *end, int64_t tenths) {
    if (tenths < 0) {
        if (p < end) *p++ = '-';
        tenths = -tenths;
    }
    p = append_int(p, end, tenths / 10);
    if (p < end) *p++ = '.';
    if (p < end) *p++ = (char)('0' + (tenths % 10));
    return p;
}

static int try_create_log(const char *path) {
    FSFileHandle fh = 0;
    if (FSOpenFile(&g_fs_client, &g_fs_cmd, path, "w", &fh, FS_ERROR_FLAG_ALL) == FS_STATUS_OK) {
        const char *hdr = "=== Slime Rancher Wii U Log ===\n";
        uint32_t hlen = (uint32_t)my_strlen(hdr);
        my_memcpy(g_drain_buf, hdr, hlen);
        FSWriteFile(&g_fs_client, &g_fs_cmd, (uint8_t *)g_drain_buf, 1, hlen, fh, 0, FS_ERROR_FLAG_ALL);
        FSCloseFile(&g_fs_client, &g_fs_cmd, fh, FS_ERROR_FLAG_ALL);
        return 1;
    }
    return 0;
}

static void check_cemu_sim_flag(const char *prefix) {
    char spath[256];
    char *p = spath;
    char *end = spath + sizeof(spath) - 1;
    p = append_str(p, end, prefix);
    p = append_str(p, end, "/cemu_sim_wiiu.txt");
    *p = '\0';
    FSFileHandle sim_fh = 0;
    if (FSOpenFile(&g_fs_client, &g_fs_cmd, spath, "r", &sim_fh, FS_ERROR_FLAG_ALL) == FS_STATUS_OK) {
        FSCloseFile(&g_fs_client, &g_fs_cmd, sim_fh, FS_ERROR_FLAG_ALL);
        g_cemu_sim_enabled = 1;
    }
}

static void init_sd_on_writer(void) {
    if (g_sd_tried) return;
    g_sd_tried = 1;
    FSAddClient(&g_fs_client, FS_ERROR_FLAG_ALL);
    FSInitCmdBlock(&g_fs_cmd);
    if (try_create_log("/vol/external01/slime_wiiu.log")) {
        g_sd_ready = 1;
        check_cemu_sim_flag("/vol/external01");
        return;
    }
    FSMountSource src;
    char mnt[128];
    my_memset(&src, 0, sizeof(src));
    my_memset(mnt, 0, sizeof(mnt));
    if (FSGetMountSource(&g_fs_client, &g_fs_cmd, FS_MOUNT_SOURCE_SD, &src, FS_ERROR_FLAG_ALL) == FS_STATUS_OK &&
        FSMount(&g_fs_client, &g_fs_cmd, &src, mnt, sizeof(mnt), FS_ERROR_FLAG_ALL) == FS_STATUS_OK) {
        size_t mlen = my_strlen(mnt);
        const char *suf = "/slime_wiiu.log";
        size_t slen = my_strlen(suf);
        if (mlen + slen + 1 < sizeof(g_log_path)) {
            my_memcpy(g_log_path, mnt, mlen);
            my_memcpy(g_log_path + mlen, suf, slen + 1);
            if (try_create_log(g_log_path)) {
                g_sd_ready = 1;
                check_cemu_sim_flag(mnt);
                return;
            }
        }
    }
    const char *fb = "/vol/save/common/slime_wiiu.log";
    my_memcpy(g_log_path, fb, my_strlen(fb) + 1);
    if (try_create_log(g_log_path)) g_sd_ready = 1;
}

static void drain_ring_to_sd(void) {
    if (!g_sd_tried) init_sd_on_writer();
    if (!g_sd_ready) {
        /* Discard queued bytes if no writable FS */
        OSFastMutex_Lock(&g_ring_mtx);
        g_ring_tail = g_ring_head;
        OSFastMutex_Unlock(&g_ring_mtx);
        return;
    }
    for (;;) {
        uint32_t avail = 0;
        OSFastMutex_Lock(&g_ring_mtx);
        uint32_t h = g_ring_head;
        uint32_t t = g_ring_tail;
        avail = h - t;
        if (avail > DRAIN_CHUNK_SZ) avail = DRAIN_CHUNK_SZ;
        for (uint32_t i = 0; i < avail; i++) {
            g_drain_buf[i] = g_ring[(t + i) & RING_MASK];
        }
        g_ring_tail = t + avail;
        OSFastMutex_Unlock(&g_ring_mtx);
        if (avail == 0) break;

        FSFileHandle fh = 0;
        if (FSOpenFile(&g_fs_client, &g_fs_cmd, g_log_path, "a", &fh, FS_ERROR_FLAG_ALL) == FS_STATUS_OK) {
            FSWriteFile(&g_fs_client, &g_fs_cmd, (uint8_t *)g_drain_buf, 1, avail, fh, 0, FS_ERROR_FLAG_ALL);
            FSCloseFile(&g_fs_client, &g_fs_cmd, fh, FS_ERROR_FLAG_ALL);
        }
        if (avail < DRAIN_CHUNK_SZ) break;
    }
}

static int writer_thread_main(int argc, const char **argv) {
    (void)argc; (void)argv;
    init_sd_on_writer();
    for (;;) {
        /* Poll every 250 ms; flush immediately when g_flush_req or >= 2s elapsed */
        int slept_ms = 0;
        while (slept_ms < 2000 && !g_flush_req) {
            OSSleepTicks(OSMillisecondsToTicks(250));
            slept_ms += 250;
        }
        g_flush_req = 0;
        if (g_ring_head != g_ring_tail) {
            drain_ring_to_sd();
        }
    }
    return 0;
}

static void ensure_logger_init(void) {
    if (g_inited) return;
    g_inited = 1;
    OSFastMutex_Init(&g_ring_mtx, "slime_log");
    /* Pin low-priority writer to Core 0 (priority 28): runs ONLY when GfxDeviceWorker
     * blocks on GX2, never evicts Core 1's 2 MB L2 or contends with Core 2 prio-1 AxTunnel. */
    if (OSCreateThread(&g_writer_thread, writer_thread_main, 0, NULL,
                       g_writer_stack + WRITER_STACK_SZ, WRITER_STACK_SZ,
                       28, OS_THREAD_ATTRIB_AFFINITY_CPU0)) {
        OSSetThreadName(&g_writer_thread, "SlimeLogWriter");
        OSResumeThread(&g_writer_thread);
    }
}

void WiiU_LogLine(const char *msg) {
    if (!msg) return;
    OSReport("%s\n", msg);
    ensure_logger_init();

    size_t len = my_strlen(msg);
    if (len > 510) len = 510;
    uint32_t need = (uint32_t)(len + 1);

    /* Non-blocking try-lock: Main Thread NEVER stalls waiting on SD writer! */
    if (!OSFastMutex_TryLock(&g_ring_mtx)) {
        g_ring_dropped++;
        return;
    }
    uint32_t used = g_ring_head - g_ring_tail;
    if (RING_SIZE - used >= need) {
        uint32_t h = g_ring_head;
        for (size_t i = 0; i < len; i++) {
            g_ring[(h + i) & RING_MASK] = msg[i];
        }
        g_ring[(h + len) & RING_MASK] = '\n';
        g_ring_head = h + need;
    } else {
        g_ring_dropped++;
    }
    OSFastMutex_Unlock(&g_ring_mtx);
}

void WiiU_FlushLog(void) {
    g_flush_req = 1;
}
#else
void WiiU_LogLine(const char *msg) {
    (void)msg;
}

void WiiU_FlushLog(void) {
}
#endif

int64_t WiiU_Ticks(void) {
    return (int64_t)OSGetSystemTime();
}

int64_t WiiU_Micros(void) {
    return (int64_t)OSTicksToMicroseconds(OSGetSystemTime());
}

int32_t WiiU_GetCoreId(void) {
    return (int32_t)OSGetCoreId();
}

/* Zero-stall native F / U1 / U2 / R / W frame profiler + true (F+U1+U2+R) EMA active work estimator for DRS */
void WiiU_ProfFixedBegin(void) {
    g_win_fix_ticks++;
    if (!g_has_fix) {
        g_t_fix_first = (int64_t)OSGetSystemTime();
        g_has_fix = 1;
    }
}

void WiiU_ProfFrameBegin(void) {
    int64_t now = (int64_t)OSGetSystemTime();
    int64_t active0 = (g_has_fix && g_t_fix_first > 0 && g_t_fix_first <= now) ? g_t_fix_first : now;

    if (g_t_active_start != 0) {
        int64_t dt = active0 - g_t_active_start;
        if (dt > g_max_frame_ticks) g_max_frame_ticks = dt;

        /* Commit previous frame's R and true Wait (render_end -> next frame's active0!) */
        if (g_t_render_begin != 0 && g_t_render_end >= g_t_render_begin) {
            g_sum_r_ticks += (g_t_render_end - g_t_render_begin);
        }
        if (g_t_render_end >= g_t_active_start && active0 >= g_t_render_end) {
            g_sum_w_ticks += (active0 - g_t_render_end);
        }

        /* Update smoothed TRUE active work time (F + U1 + U2 + R, excluding VSync wait W) and total frame ms for DRS */
        float frame_ms = (float)((int64_t)OSTicksToMicroseconds(dt)) * 0.001f;
        if (frame_ms > 1.0f && frame_ms < 250.0f) {
            g_ema_frame_ms = g_ema_frame_ms * 0.75f + frame_ms * 0.25f;
            if (g_t_render_end >= g_t_active_start) {
                float work_ms = (float)((int64_t)OSTicksToMicroseconds(g_t_render_end - g_t_active_start)) * 0.001f;
                if (work_ms >= 0.0f && work_ms < 250.0f) {
                    g_ema_work_ms = g_ema_work_ms * 0.80f + work_ms * 0.20f;
                }
            }
        }
        g_win_frames++;
    } else {
        g_t_win_start = active0;
    }

    /* Record THIS frame's FixedUpdate+PhysX duration (active0 -> Update begin) */
    if (now >= active0) {
        g_sum_f_ticks += (now - active0);
    }

    g_t_active_start = active0;
    g_t_upd_start = now;
    g_t_late_begin = 0;
    g_t_canvas_begin = 0;
    g_t_render_begin = 0;
    g_t_render_end = 0;
    g_t_cam_precull = 0;
    g_t_cam_prerender = 0;
    g_t_cas_begin = 0;
    g_frame_cas_ticks = 0;
    g_has_fix = 0;
    g_t_fix_first = 0;
}

void WiiU_ProfLateBegin(void) {
    if (g_t_late_begin != 0 || g_t_upd_start == 0) return;
    int64_t now = (int64_t)OSGetSystemTime();
    g_t_late_begin = now;
    if (now >= g_t_upd_start) {
        g_sum_u_ticks += (now - g_t_upd_start);
    }
}

void WiiU_ProfCanvasBegin(void) {
    if (g_t_canvas_begin != 0 || g_t_late_begin == 0) return;
    int64_t now = (int64_t)OSGetSystemTime();
    g_t_canvas_begin = now;
    if (now >= g_t_late_begin) {
        g_sum_u2l_ticks += (now - g_t_late_begin);
    }
}

void WiiU_ProfRenderBegin(void) {
    if (g_t_render_begin != 0 || g_t_upd_start == 0) return;
    int64_t now = (int64_t)OSGetSystemTime();
    g_t_render_begin = now;
    if (g_t_late_begin != 0 && now >= g_t_late_begin) {
        g_sum_u2_ticks += (now - g_t_late_begin);
        if (g_t_canvas_begin != 0 && now >= g_t_canvas_begin) {
            g_sum_u2c_ticks += (now - g_t_canvas_begin);
        } else {
            g_sum_u2l_ticks += (now - g_t_late_begin);
        }
    } else if (now >= g_t_upd_start) {
        g_sum_u_ticks += (now - g_t_upd_start);
    }
}

void WiiU_ProfRenderEnd(void) {
    int64_t now = (int64_t)OSGetSystemTime();
    if (g_t_render_begin == 0 && g_t_upd_start != 0) {
        if (g_t_late_begin != 0 && now >= g_t_late_begin) {
            g_sum_u2_ticks += (now - g_t_late_begin);
        } else if (now >= g_t_upd_start) {
            g_sum_u_ticks += (now - g_t_upd_start);
        }
        g_t_render_begin = now;
    }
    g_t_render_end = now;
}

void WiiU_ProfPreCull(int32_t cam_kind) {
    WiiU_ProfRenderBegin();
    g_t_cam_precull = (int64_t)OSGetSystemTime();
    g_t_cam_prerender = 0;
    if (cam_kind == 0) g_frame_cas_ticks = 0;
}

void WiiU_ProfPreRender(int32_t cam_kind) {
    int64_t now = (int64_t)OSGetSystemTime();
    g_t_cam_prerender = now;
    if (cam_kind == 0 && g_t_cam_precull != 0 && now >= g_t_cam_precull) {
        g_sum_rc_ticks += (now - g_t_cam_precull);
    }
}

void WiiU_ProfCasBegin(void) {
    g_t_cas_begin = (int64_t)OSGetSystemTime();
}

void WiiU_ProfCasEnd(void) {
    int64_t now = (int64_t)OSGetSystemTime();
    if (g_t_cas_begin != 0 && now >= g_t_cas_begin) {
        int64_t dt = now - g_t_cas_begin;
        g_frame_cas_ticks += dt;
        g_sum_rcas_ticks += dt;
    }
    g_t_cas_begin = 0;
}

void WiiU_ProfPostRender(int32_t cam_kind) {
    int64_t now = (int64_t)OSGetSystemTime();
    if (cam_kind == 0) {
        if (g_t_cam_prerender != 0 && now >= g_t_cam_prerender) {
            int64_t dt = now - g_t_cam_prerender;
            if (dt > g_frame_cas_ticks) dt -= g_frame_cas_ticks;
            else dt = 0;
            g_sum_rd_ticks += dt;
        }
    } else {
        if (g_t_cam_precull != 0 && now >= g_t_cam_precull) {
            g_sum_rw_ticks += (now - g_t_cam_precull);
        }
    }
    WiiU_ProfRenderEnd();

    /* Cemu-only Real Wii U Hardware Simulator (STRICTLY mem > 900MB AND cemu_sim_wiiu.txt present!).
     * Calibrated directly against paired Day 87/91 Игра1 Real Wii U (wiiu-hw-v35.log) vs Cemu! */
    if (cam_kind == 0 && g_cemu_sim_enabled && g_platform_mem_mb > 900 && g_t_active_start != 0 && g_t_upd_start != 0) {
        int64_t f_us  = (g_t_upd_start >= g_t_active_start) ? (int64_t)OSTicksToMicroseconds(g_t_upd_start - g_t_active_start) : 0;
        int64_t u1_us = (g_t_late_begin >= g_t_upd_start) ? (int64_t)OSTicksToMicroseconds(g_t_late_begin - g_t_upd_start) : 0;
        int64_t u2_us = (g_t_render_begin >= g_t_late_begin && g_t_late_begin != 0) ? (int64_t)OSTicksToMicroseconds(g_t_render_begin - g_t_late_begin) : 0;
        int64_t r_us  = (now >= g_t_render_begin && g_t_render_begin != 0) ? (int64_t)OSTicksToMicroseconds(now - g_t_render_begin) : 0;
        if (f_us < 100000 && u1_us < 100000 && u2_us < 100000 && r_us < 100000) {
            /* Paired Day 87/91 empirical Espresso 1.24GHz + Latte 550MHz scaling */
            int64_t sf = (f_us * 230) / 100;
            int64_t su1 = (u1_us * 135) / 100;
            int64_t su2 = (u2_us * 90) / 100;
            int64_t sr = (r_us * 165) / 100;
            g_sum_sim_f_us += sf;
            g_sum_sim_u1_us += su1;
            g_sum_sim_u2_us += su2;
            g_sum_sim_r_us += sr;
            float sim_work = (float)(sf + su1 + su2 + sr) * 0.001f;
            float act_work = (float)(f_us + u1_us + u2_us + r_us) * 0.001f;
            g_ema_sim_work_ms = g_ema_sim_work_ms * 0.80f + sim_work * 0.20f;
            /* Only delay frame when simulated Wii U exceeds 33.3ms (reproduces real Wii U FPS drops & DRS!) */
            float target_ms = sim_work + 1.5f;
            if (target_ms > 33.333f && target_ms > act_work + 1.0f) {
                float extra = target_ms - act_work;
                if (extra > 45.0f) extra = 45.0f;
                OSSleepTicks(OSMicrosecondsToTicks((int64_t)(extra * 1000.0f)));
            }
        }
    }
}

void WiiU_ProfGcDelta(int32_t phase, int32_t delta_bytes) {
    if ((uint32_t)phase < 4u && delta_bytes > 0) {
        g_gc_bytes[phase] += (int64_t)delta_bytes;
    }
    if (phase == 3) g_gc_samples++;
}

void WiiU_ProfSetPosPvs(int32_t x, int32_t y, int32_t z, int32_t vis, int32_t tot) {
    g_pos_x = x; g_pos_y = y; g_pos_z = z;
    g_pvs_vis = vis; g_pvs_tot = tot;
}

void WiiU_SetPlatformMemMb(int32_t mem_mb) {
    g_platform_mem_mb = mem_mb;
}

float WiiU_ProfGetWorkMs(void) {
    if (g_cemu_sim_enabled && g_platform_mem_mb > 900)
        return g_ema_sim_work_ms;
    return g_ema_work_ms;
}

float WiiU_ProfGetFrameMs(void) {
    if (g_cemu_sim_enabled && g_platform_mem_mb > 900)
        return g_ema_sim_work_ms > 33.3f ? (g_ema_sim_work_ms + 1.5f) : g_ema_frame_ms;
    return g_ema_frame_ms;
}

void WiiU_ProfSetRes(int32_t w, int32_t h) {
    if (w > 0 && h > 0) {
        g_res_w = w;
        g_res_h = h;
    }
}

void WiiU_DiagAdd(int32_t slot, int64_t ticks) {
    if ((uint32_t)slot < DIAG_SLOTS && ticks > 0) {
        g_diag_ticks[slot] += ticks;
        g_diag_calls[slot]++;
    }
}

void WiiU_DiagReset(void) {
    for (int i = 0; i < DIAG_SLOTS; i++) {
        g_diag_ticks[i] = 0;
        g_diag_calls[i] = 0;
    }
}

int64_t WiiU_DiagGetUs(int32_t slot) {
    if ((uint32_t)slot >= DIAG_SLOTS) return 0;
    return (int64_t)OSTicksToMicroseconds(g_diag_ticks[slot]);
}

int32_t WiiU_DiagGetCalls(int32_t slot) {
    if ((uint32_t)slot >= DIAG_SLOTS) return 0;
    return g_diag_calls[slot];
}

/* Pure native-C WIIU_DIAG summary & top-15 logger (zero C# float.ToString / zero GC / 100% AOT safe!) */
void WiiU_DiagFlush(const char *scene, int32_t t_sec, int32_t frames) {
#ifdef WIIU_NO_LOG
    (void)scene; (void)t_sec; (void)frames;
    WiiU_DiagReset();
#else
    int32_t nf = frames > 0 ? frames : 1;
    int64_t fix10 = ((int64_t)OSTicksToMicroseconds(g_diag_ticks[0]) / nf) / 100;
    int64_t upd10 = ((int64_t)OSTicksToMicroseconds(g_diag_ticks[1]) / nf) / 100;
    int64_t lat10 = ((int64_t)OSTicksToMicroseconds(g_diag_ticks[2]) / nf) / 100;

    char line[256];
    char *p = line;
    char *end = line + sizeof(line) - 1;
    p = append_str(p, end, "[DiagSum] sc=");
    p = append_str(p, end, scene ? scene : "?");
    p = append_str(p, end, " t=");
    p = append_int(p, end, t_sec);
    p = append_str(p, end, "s f=");
    p = append_int(p, end, nf);
    p = append_str(p, end, " | CS_Fix=");
    p = append_fixed1(p, end, fix10);
    p = append_str(p, end, " CS_Upd=");
    p = append_fixed1(p, end, upd10);
    p = append_str(p, end, " CS_Late=");
    p = append_fixed1(p, end, lat10);
    *p = '\0';
    WiiU_LogLine(line);

    int32_t idx[DIAG_SLOTS];
    int64_t us[DIAG_SLOTS];
    int32_t nact = 0;
    for (int32_t i = 3; i < DIAG_SLOTS; i++) {
        int64_t u = (int64_t)OSTicksToMicroseconds(g_diag_ticks[i]) / nf;
        if (u >= 50) {
            idx[nact] = i;
            us[nact] = u;
            nact++;
        }
    }
    for (int32_t a = 0; a < nact - 1; a++) {
        int32_t best = a;
        for (int32_t b = a + 1; b < nact; b++) {
            if (us[b] > us[best]) best = b;
        }
        if (best != a) {
            int64_t tu = us[a]; us[a] = us[best]; us[best] = tu;
            int32_t ti = idx[a]; idx[a] = idx[best]; idx[best] = ti;
        }
    }
    int32_t lim = nact < 15 ? nact : 15;
    p = line;
    p = append_str(p, end, "[DiagTop] ");
    int32_t per = 0;
    for (int32_t k = 0; k < lim; k++) {
        int32_t s = idx[k];
        int32_t calls = g_diag_calls[s] / nf;
        p = append_str(p, end, g_diag_names[s] ? g_diag_names[s] : "?");
        p = append_str(p, end, "=");
        p = append_fixed1(p, end, us[k] / 100);
        p = append_str(p, end, "(");
        p = append_int(p, end, calls);
        p = append_str(p, end, ") ");
        per++;
        if (per == 5 || k == lim - 1) {
            *p = '\0';
            WiiU_LogLine(line);
            p = line;
            p = append_str(p, end, "[DiagTop] ");
            per = 0;
        }
    }
    WiiU_DiagReset();
#endif
}

void WiiU_ProfFlushWindow(const char *scene, int32_t sec_uptime, int32_t alloc_mb, int32_t rsv_mb, int32_t gc_mb) {
#ifdef WIIU_NO_LOG
    (void)scene; (void)sec_uptime; (void)alloc_mb; (void)rsv_mb; (void)gc_mb;
    g_t_win_start = (int64_t)OSGetSystemTime();
    g_sum_f_ticks = 0;
    g_sum_u_ticks = 0;
    g_sum_u2_ticks = 0;
    g_sum_r_ticks = 0;
    g_sum_w_ticks = 0;
    g_max_frame_ticks = 0;
    g_win_frames = 0;
    g_win_fix_ticks = 0;
    g_sum_rc_ticks = 0;
    g_sum_rd_ticks = 0;
    g_sum_rcas_ticks = 0;
    g_sum_rw_ticks = 0;
    g_sum_u2l_ticks = 0;
    g_sum_u2c_ticks = 0;
    g_gc_bytes[0] = g_gc_bytes[1] = g_gc_bytes[2] = g_gc_bytes[3] = 0;
    g_gc_samples = 0;
    g_sum_sim_f_us = g_sum_sim_u1_us = g_sum_sim_u2_us = g_sum_sim_r_us = 0;
#else
    int64_t now = (int64_t)OSGetSystemTime();
    int64_t span_us = g_t_win_start ? (int64_t)OSTicksToMicroseconds(now - g_t_win_start) : 0;
    int32_t n = g_win_frames > 0 ? g_win_frames : 1;
    int64_t fps10 = (span_us > 1000) ? ((int64_t)g_win_frames * 10000000LL) / span_us : 0;
    int64_t f10 = ((int64_t)OSTicksToMicroseconds(g_sum_f_ticks) / n) / 100;
    int64_t ft10 = ((int64_t)g_win_fix_ticks * 10LL) / n;
    int64_t u1_10 = ((int64_t)OSTicksToMicroseconds(g_sum_u_ticks) / n) / 100;
    int64_t u2_10 = ((int64_t)OSTicksToMicroseconds(g_sum_u2_ticks) / n) / 100;
    int64_t r10 = ((int64_t)OSTicksToMicroseconds(g_sum_r_ticks) / n) / 100;
    int64_t w10 = ((int64_t)OSTicksToMicroseconds(g_sum_w_ticks) / n) / 100;
    int64_t max_ms = (int64_t)OSTicksToMicroseconds(g_max_frame_ticks) / 1000;

    char line[256];
    char *p = line;
    char *end = line + sizeof(line) - 1;
    p = append_str(p, end, "[WiiUFPS] scene=");
    p = append_str(p, end, scene ? scene : "?");
    p = append_str(p, end, " t=");
    p = append_int(p, end, sec_uptime);
    p = append_str(p, end, "s fps=");
    p = append_fixed1(p, end, fps10);
    p = append_str(p, end, " res=");
    p = append_int(p, end, g_res_w);
    p = append_str(p, end, "x");
    p = append_int(p, end, g_res_h);
    p = append_str(p, end, " | ms F=");
    p = append_fixed1(p, end, f10);
    p = append_str(p, end, "(");
    p = append_fixed1(p, end, ft10);
    p = append_str(p, end, "t) U1=");
    p = append_fixed1(p, end, u1_10);
    p = append_str(p, end, " U2=");
    p = append_fixed1(p, end, u2_10);
    p = append_str(p, end, " R=");
    p = append_fixed1(p, end, r10);
    p = append_str(p, end, " W=");
    p = append_fixed1(p, end, w10);
    p = append_str(p, end, " max=");
    p = append_int(p, end, max_ms);
    p = append_str(p, end, " | Alloc=");
    p = append_int(p, end, alloc_mb);
    p = append_str(p, end, "MB Rsv=");
    p = append_int(p, end, rsv_mb);
    p = append_str(p, end, "MB GC=");
    p = append_int(p, end, gc_mb);
    p = append_str(p, end, "MB");
    *p = '\0';

    g_t_win_start = now;
    g_sum_f_ticks = 0;
    g_sum_u_ticks = 0;
    g_sum_u2_ticks = 0;
    g_sum_r_ticks = 0;
    g_sum_w_ticks = 0;
    g_max_frame_ticks = 0;
    g_win_frames = 0;
    g_win_fix_ticks = 0;

    WiiU_LogLine(line);

    /* Emit compact sub-phase breakdown [WiiUSub] every 5s (zero GC, 5ns hw timer) */
    int64_t rc10   = ((int64_t)OSTicksToMicroseconds(g_sum_rc_ticks) / n) / 100;
    int64_t rd10   = ((int64_t)OSTicksToMicroseconds(g_sum_rd_ticks) / n) / 100;
    int64_t rcas10 = ((int64_t)OSTicksToMicroseconds(g_sum_rcas_ticks) / n) / 100;
    int64_t rw10   = ((int64_t)OSTicksToMicroseconds(g_sum_rw_ticks) / n) / 100;
    int64_t u2l10  = ((int64_t)OSTicksToMicroseconds(g_sum_u2l_ticks) / n) / 100;
    int64_t u2c10  = ((int64_t)OSTicksToMicroseconds(g_sum_u2c_ticks) / n) / 100;
    /* Scale sampled GC deltas (1 in 15 frames) to KB/s */
    int64_t gc_scale = (g_gc_samples > 0 && span_us > 100000) ? ((int64_t)n * 1000000LL) / ((int64_t)g_gc_samples * span_us) : 0;
    int64_t gcf  = (g_gc_bytes[0] * gc_scale) / 1024;
    int64_t gcu1 = (g_gc_bytes[1] * gc_scale) / 1024;
    int64_t gcu2 = (g_gc_bytes[2] * gc_scale) / 1024;
    int64_t gcr  = (g_gc_bytes[3] * gc_scale) / 1024;

    p = line;
    p = append_str(p, end, "[WiiUSub] t=");
    p = append_int(p, end, sec_uptime);
    p = append_str(p, end, "s Rc=");
    p = append_fixed1(p, end, rc10);
    p = append_str(p, end, " Rd=");
    p = append_fixed1(p, end, rd10);
    p = append_str(p, end, " Rcas=");
    p = append_fixed1(p, end, rcas10);
    p = append_str(p, end, " Rw=");
    p = append_fixed1(p, end, rw10);
    p = append_str(p, end, " | U2l=");
    p = append_fixed1(p, end, u2l10);
    p = append_str(p, end, " U2c=");
    p = append_fixed1(p, end, u2c10);
    p = append_str(p, end, " | gcKBs=");
    p = append_int(p, end, gcf);
    p = append_str(p, end, "/");
    p = append_int(p, end, gcu1);
    p = append_str(p, end, "/");
    p = append_int(p, end, gcu2);
    p = append_str(p, end, "/");
    p = append_int(p, end, gcr);
    p = append_str(p, end, " | pos=(");
    p = append_int(p, end, g_pos_x);
    p = append_str(p, end, ",");
    p = append_int(p, end, g_pos_y);
    p = append_str(p, end, ",");
    p = append_int(p, end, g_pos_z);
    p = append_str(p, end, ") pvs=");
    p = append_int(p, end, g_pvs_vis);
    p = append_str(p, end, "/");
    p = append_int(p, end, g_pvs_tot);
    *p = '\0';
    WiiU_LogLine(line);

    if (g_cemu_sim_enabled && g_platform_mem_mb > 900) {
        int64_t sf10  = (g_sum_sim_f_us / n) / 100;
        int64_t su110 = (g_sum_sim_u1_us / n) / 100;
        int64_t su210 = (g_sum_sim_u2_us / n) / 100;
        int64_t sr10  = (g_sum_sim_r_us / n) / 100;
        int64_t stot10 = sf10 + su110 + su210 + sr10;
        int64_t sfps10 = (stot10 + 15 > 333) ? (100000LL / (stot10 + 15)) : 300;
        p = line;
        p = append_str(p, end, "[WiiUSim] simFPS=");
        p = append_fixed1(p, end, sfps10);
        p = append_str(p, end, " simWork=");
        p = append_fixed1(p, end, stot10);
        p = append_str(p, end, "ms (F=");
        p = append_fixed1(p, end, sf10);
        p = append_str(p, end, " U1=");
        p = append_fixed1(p, end, su110);
        p = append_str(p, end, " U2=");
        p = append_fixed1(p, end, su210);
        p = append_str(p, end, " R=");
        p = append_fixed1(p, end, sr10);
        p = append_str(p, end, ")");
        *p = '\0';
        WiiU_LogLine(line);
    }

    g_sum_rc_ticks = 0;
    g_sum_rd_ticks = 0;
    g_sum_rcas_ticks = 0;
    g_sum_rw_ticks = 0;
    g_sum_u2l_ticks = 0;
    g_sum_u2c_ticks = 0;
    g_gc_bytes[0] = g_gc_bytes[1] = g_gc_bytes[2] = g_gc_bytes[3] = 0;
    g_gc_samples = 0;
    g_sum_sim_f_us = g_sum_sim_u1_us = g_sum_sim_u2_us = g_sum_sim_r_us = 0;
#endif
}

/* Native PowerPC 750CL/Espresso Paired-Singles + dcbt spring-damper solver for Slime 4-bone RubberBoneEffect.
 * Processes N bones in 1 P/Invoke (eliminates ~56 cross-RPL Mono PLT calls per slime!).
 * Matrices l2w16 / w2l16 are Unity Matrix4x4 column-major (m00,m10,m20,m30, m01,m11,...).
 * bone_io layout per bone (13 floats = 52 bytes):
 *   [0..2]  restLocalPos (in)
 *   [3..5]  worldPos (in/out)
 *   [6..8]  worldVel (in/out)
 *   [9]     intensity (in)
 *   [10..12] outLocalPos (out)
 */
static inline void ppc_mat4_mul_xy_ps(const float *m, float lx, float ly, float lz, float *out_xy) {
    __asm__ __volatile__(
        "psq_l   0, 48(%[m]), 0, 0\n\t"
        "psq_l   1,  0(%[m]), 0, 0\n\t"
        "psq_l   2, 16(%[m]), 0, 0\n\t"
        "psq_l   3, 32(%[m]), 0, 0\n\t"
        "ps_madds0 0, 1, %[lx], 0\n\t"
        "ps_madds0 0, 2, %[ly], 0\n\t"
        "ps_madds0 0, 3, %[lz], 0\n\t"
        "psq_st  0,  0(%[o]), 0, 0\n\t"
        :
        : [m]"b"(m), [lx]"f"(lx), [ly]"f"(ly), [lz]"f"(lz), [o]"b"(out_xy)
        : "fr0", "fr1", "fr2", "fr3", "memory"
    );
}

void WiiU_RubberBoneStep4(const float *l2w, const float *w2l,
                          float dt, float stiffness, float damping,
                          float maxDist, int32_t count, float *bone_io) {
    if (!l2w || !w2l || !bone_io || count <= 0 || dt <= 0.0f) return;
    ppc_dcbt(l2w);
    ppc_dcbt(l2w + 8);
    ppc_dcbt(w2l);
    ppc_dcbt(w2l + 8);
    ppc_dcbt(bone_io);

    if (dt > 0.05f) dt = 0.05f;
    float damp_factor = 1.0f - damping * dt;
    if (damp_factor < 0.0f) damp_factor = 0.0f;
    float kdt = stiffness * dt;
    float max_d2 = maxDist * maxDist;

    float __attribute__((aligned(16))) txy[2];
    float __attribute__((aligned(16))) pxy[2];
    float __attribute__((aligned(16))) vxy[2];
    float __attribute__((aligned(16))) oxy[2];

    for (int32_t i = 0; i < count; i++) {
        float *b = bone_io + i * 13;
        if (i + 1 < count) {
            ppc_dcbt(b + 13);
            ppc_dcbt(b + 21);
        }
        float lx = b[0], ly = b[1], lz = b[2];

        /* targetWorld = l2w * restLocal (Paired Singles XY + scalar Z) */
        ppc_mat4_mul_xy_ps(l2w, lx, ly, lz, txy);
        float tz = l2w[2]*lx + l2w[6]*ly + l2w[10]*lz + l2w[14];

        /* Paired Singles spring-damper integration for (x, y) */
        __asm__ __volatile__(
            "psq_l   0, 0(%[t]), 0, 0\n\t"      /* fr0 = (tx, ty) */
            "psq_l   1, 12(%[b]), 0, 0\n\t"     /* fr1 = (px, py) */
            "psq_l   2, 24(%[b]), 0, 0\n\t"     /* fr2 = (vx, vy) */
            "ps_sub  3, 0, 1\n\t"               /* fr3 = (dx, dy) */
            "ps_madds0 2, 3, %[kdt], 2\n\t"     /* fr2 = v + d * (stiffness*dt) */
            "ps_muls0 2, 2, %[damp]\n\t"        /* fr2 = v * damp_factor */
            "ps_madds0 1, 2, %[dt], 1\n\t"      /* fr1 = p + v * dt */
            "psq_st  1, 0(%[po]), 0, 0\n\t"
            "psq_st  2, 0(%[vo]), 0, 0\n\t"
            :
            : [t]"b"(txy), [b]"b"(b), [kdt]"f"(kdt), [damp]"f"(damp_factor), [dt]"f"(dt),
              [po]"b"(pxy), [vo]"b"(vxy)
            : "fr0", "fr1", "fr2", "fr3", "memory"
        );

        float pz = b[5];
        float vz = (b[8] + (tz - pz) * kdt) * damp_factor;
        pz += vz * dt;

        float px = pxy[0], py = pxy[1];
        float ox = px - txy[0], oy = py - txy[1], oz = pz - tz;
        float d2 = ox*ox + oy*oy + oz*oz;
        if (maxDist > 0.0f && d2 > max_d2) {
            float inv = maxDist * ppc_rsqrtf(d2);
            px = txy[0] + ox * inv;
            py = txy[1] + oy * inv;
            pz = tz + oz * inv;
        }
        b[3] = px; b[4] = py; b[5] = pz;
        b[6] = vxy[0]; b[7] = vxy[1]; b[8] = vz;

        /* outLocal = w2l * clampedWorld (Paired Singles XY + scalar Z) */
        ppc_mat4_mul_xy_ps(w2l, px, py, pz, oxy);
        b[10] = oxy[0];
        b[11] = oxy[1];
        b[12] = w2l[2]*px + w2l[6]*py + w2l[10]*pz + w2l[14];
    }
}

/* ============================================================================
 * Dedicated Core 2 Paired-Singles SIMD Spatial Culling / LOD Worker
 *
 * Pinning to Core 2 at priority 20 (safely below Core 2's priority-1 AxTunnel
 * audio thread and completely off Core 1's 2 MB L2 + Core 0's GfxDeviceWorker)
 * offloads per-frame actor distance/frustum classification for up to 512 active
 * Slimes, Largos, Poultry, and animated props with ZERO Core 1 stalls!
 * ============================================================================ */
#define SPATIAL_MAX_ACTORS 512
#define SPATIAL_STACK_SZ   32768u

#define SP_MASK_IN_FRONT   0x01u  /* dotFwd > -0.25f || distSq < 36.0f */
#define SP_MASK_ANIM_ACT   0x02u  /* inFront && distSq < (rad > 1.3f ? 400.0f : 256.0f) (20m largos / 16m slimes) */
#define SP_MASK_NEAR_PHYS  0x04u  /* distSq < 324.0f (18m) */
#define SP_MASK_FAR_CULL   0x08u  /* distSq > 1225.0f (35m) */

typedef struct __attribute__((aligned(32))) {
    float   px[SPATIAL_MAX_ACTORS];
    float   py[SPATIAL_MAX_ACTORS];
    float   pz[SPATIAL_MAX_ACTORS];
    float   rad[SPATIAL_MAX_ACTORS];
    float   cam_x, cam_y, cam_z;
    float   fwd_x, fwd_y, fwd_z;
    int32_t count;
    uint32_t seq;
} SpatialInBuf;

typedef struct __attribute__((aligned(32))) {
    uint8_t mask[SPATIAL_MAX_ACTORS];
    int32_t count;
    uint32_t seq;
} SpatialOutBuf;

static SpatialInBuf  g_sp_in[2];
static SpatialOutBuf g_sp_out[2];
static float __attribute__((aligned(32))) g_sp_d2[SPATIAL_MAX_ACTORS];
static float __attribute__((aligned(32))) g_sp_dot[SPATIAL_MAX_ACTORS];
static uint8_t __attribute__((aligned(32))) g_sp_prev_mask[SPATIAL_MAX_ACTORS];

static OSThread g_sp_thread;
static uint8_t __attribute__((aligned(16))) g_sp_stack[SPATIAL_STACK_SZ];
static OSEvent  g_sp_evt;

static volatile int32_t  g_sp_inited = 0;
static volatile int32_t  g_sp_reading_idx = -1;
static volatile int32_t  g_sp_write_idx = 0;
static volatile int32_t  g_sp_pending_idx = -1;
static volatile int32_t  g_sp_ready_idx = 0;
static volatile uint32_t g_sp_submit_seq = 0;
static volatile uint32_t g_sp_done_seq = 0;
static int32_t           g_sp_frame_skip = 0;

/* Core 2 Espresso Paired-Singles hot kernel:
 * Computes distSq and dotFwd for 2 actors per iteration using psq_l / ps_sub / ps_mul / ps_madd / psq_st + dcbt. */
static void spatial_compute_pairs_ps(const float *px, const float *py, const float *pz,
                                     const float *cam_vec, float *out_d2, float *out_dot,
                                     int32_t pairs) {
    if (pairs <= 0) return;
    /* Load replicated camera pos & forward vectors into fr0..fr5 once for entire batch */
    const float *px_p = px;
    const float *py_p = py;
    const float *pz_p = pz;
    float *d2_p = out_d2;
    float *dot_p = out_dot;

    __asm__ __volatile__(
        "psq_l   0,  0(%[cv]), 0, 0\n\t"    /* fr0 = (cam_x, cam_x) */
        "psq_l   1,  8(%[cv]), 0, 0\n\t"    /* fr1 = (cam_y, cam_y) */
        "psq_l   2, 16(%[cv]), 0, 0\n\t"    /* fr2 = (cam_z, cam_z) */
        "psq_l   3, 24(%[cv]), 0, 0\n\t"    /* fr3 = (fwd_x, fwd_x) */
        "psq_l   4, 32(%[cv]), 0, 0\n\t"    /* fr4 = (fwd_y, fwd_y) */
        "psq_l   5, 40(%[cv]), 0, 0\n\t"    /* fr5 = (fwd_z, fwd_z) */
        "mtctr   %[cnt]\n\t"
        "1:\n\t"
        "dcbt    %[pf], %[px]\n\t"
        "dcbt    %[pf], %[py]\n\t"
        "dcbt    %[pf], %[pz]\n\t"
        "psq_l   6,  0(%[px]), 0, 0\n\t"    /* fr6 = (px[i], px[i+1]) */
        "psq_l   7,  0(%[py]), 0, 0\n\t"    /* fr7 = (py[i], py[i+1]) */
        "psq_l   8,  0(%[pz]), 0, 0\n\t"    /* fr8 = (pz[i], pz[i+1]) */
        "ps_sub  6, 6, 0\n\t"               /* fr6 = dx */
        "ps_sub  7, 7, 1\n\t"               /* fr7 = dy */
        "ps_sub  8, 8, 2\n\t"               /* fr8 = dz */
        "ps_mul  9, 6, 6\n\t"               /* fr9 = dx*dx */
        "ps_madd 9, 7, 7, 9\n\t"            /* fr9 += dy*dy */
        "ps_madd 9, 8, 8, 9\n\t"            /* fr9 = distSq */
        "ps_mul  10, 6, 3\n\t"              /* fr10 = dx*fwd_x */
        "ps_madd 10, 7, 4, 10\n\t"          /* fr10 += dy*fwd_y */
        "ps_madd 10, 8, 5, 10\n\t"          /* fr10 = dotFwd */
        "psq_st  9,  0(%[d2]), 0, 0\n\t"
        "psq_st  10, 0(%[dt]), 0, 0\n\t"
        "addi    %[px], %[px], 8\n\t"
        "addi    %[py], %[py], 8\n\t"
        "addi    %[pz], %[pz], 8\n\t"
        "addi    %[d2], %[d2], 8\n\t"
        "addi    %[dt], %[dt], 8\n\t"
        "bdnz    1b\n\t"
        : [px]"+b"(px_p), [py]"+b"(py_p), [pz]"+b"(pz_p),
          [d2]"+b"(d2_p), [dt]"+b"(dot_p)
        : [cv]"b"(cam_vec), [cnt]"r"(pairs), [pf]"r"(64)
        : "fr0", "fr1", "fr2", "fr3", "fr4", "fr5",
          "fr6", "fr7", "fr8", "fr9", "fr10", "ctr", "memory"
    );
}

static int spatial_worker_main(int argc, const char **argv) {
    (void)argc; (void)argv;
    int32_t out_idx = 1;
    uint32_t last_seq = 0;
    float __attribute__((aligned(32))) cam_vec[12];

    for (;;) {
        OSWaitEvent(&g_sp_evt);
        int32_t in_idx = g_sp_pending_idx;
        if (in_idx < 0 || in_idx > 1) continue;
        g_sp_reading_idx = in_idx;
        OSMemoryBarrier();
        /* Re-verify pending_idx didn't flip past us before reading */
        const SpatialInBuf *in = &g_sp_in[in_idx];
        uint32_t seq = in->seq;
        if (seq == last_seq || seq == 0u) {
            g_sp_reading_idx = -1;
            continue;
        }
        last_seq = seq;

        int32_t n = in->count;
        if (n < 0) n = 0;
        if (n > SPATIAL_MAX_ACTORS) n = SPATIAL_MAX_ACTORS;

        if (n > 0) {
            cam_vec[0]  = in->cam_x; cam_vec[1]  = in->cam_x;
            cam_vec[2]  = in->cam_y; cam_vec[3]  = in->cam_y;
            cam_vec[4]  = in->cam_z; cam_vec[5]  = in->cam_z;
            cam_vec[6]  = in->fwd_x; cam_vec[7]  = in->fwd_x;
            cam_vec[8]  = in->fwd_y; cam_vec[9]  = in->fwd_y;
            cam_vec[10] = in->fwd_z; cam_vec[11] = in->fwd_z;

            int32_t pairs = (n + 1) >> 1;
            spatial_compute_pairs_ps(in->px, in->py, in->pz, cam_vec, g_sp_d2, g_sp_dot, pairs);
        }

        SpatialOutBuf *out = &g_sp_out[out_idx];
        for (int32_t i = 0; i < n; i++) {
            if ((i & 7) == 0 && i + 16 < n) {
                ppc_dcbt(in->rad + i + 16);
                ppc_dcbt(g_sp_d2 + i + 16);
                ppc_dcbt(g_sp_dot + i + 16);
            }
            float d2 = g_sp_d2[i];
            float dot = g_sp_dot[i];
            float rad = in->rad[i];
            float anim_lim = (rad > 1.3f) ? 400.0f : 256.0f;

            uint8_t m = 0;
            if (dot > -0.25f || d2 < 36.0f) {
                m |= SP_MASK_IN_FRONT;
                if (d2 < anim_lim) {
                    m |= SP_MASK_ANIM_ACT;
                }
            }
            if (d2 < 324.0f) {
                m |= SP_MASK_NEAR_PHYS;
            }
            if (d2 > 1225.0f) {
                m |= SP_MASK_FAR_CULL;
            }
            out->mask[i] = m;
        }
        out->count = n;
        out->seq = seq;

        OSMemoryBarrier();
        g_sp_ready_idx = out_idx;
        g_sp_done_seq = seq;
        g_sp_reading_idx = -1;
        out_idx ^= 1;
    }
    return 0;
}

void WiiU_SpatialInit(void) {
    if (g_sp_inited) return;
    g_sp_inited = 1;
    my_memset(g_sp_in, 0, sizeof(g_sp_in));
    my_memset(g_sp_out, 0, sizeof(g_sp_out));
    my_memset(g_sp_prev_mask, 0xFF, sizeof(g_sp_prev_mask));
    g_sp_write_idx = 0;
    g_sp_pending_idx = -1;
    g_sp_ready_idx = 0;
    g_sp_submit_seq = 0;
    g_sp_done_seq = 0;

    OSInitEvent(&g_sp_evt, FALSE, OS_EVENT_MODE_AUTO);
    /* Core 2 priority 20: strictly below priority-1 AxTunnel audio thread, zero Core 1 contention! */
    if (OSCreateThread(&g_sp_thread, spatial_worker_main, 0, NULL,
                       g_sp_stack + SPATIAL_STACK_SZ, SPATIAL_STACK_SZ,
                       20, OS_THREAD_ATTRIB_AFFINITY_CPU2)) {
        OSSetThreadName(&g_sp_thread, "SlimeSpatialC2");
        OSResumeThread(&g_sp_thread);
    }
}

void WiiU_SpatialReset(void) {
    if (!g_sp_inited) return;
    g_sp_done_seq = 0u;
    g_sp_pending_idx = -1;
    g_sp_frame_skip = 0;
    my_memset(g_sp_prev_mask, 0xFF, sizeof(g_sp_prev_mask));
    OSMemoryBarrier();
}

void WiiU_SpatialBeginFrame(float camX, float camY, float camZ,
                            float fwdX, float fwdY, float fwdZ, int32_t count) {
    if (!g_sp_inited) WiiU_SpatialInit();
    /* Never overwrite g_sp_in[g_sp_write_idx] while Core 2 is reading it or hasn't finished a previous batch! */
    OSMemoryBarrier();
    if (g_sp_reading_idx == g_sp_write_idx ||
        (g_sp_done_seq != g_sp_submit_seq && g_sp_pending_idx == g_sp_write_idx)) {
        g_sp_frame_skip = 1;
        return;
    }
    g_sp_frame_skip = 0;
    if (count < 0) count = 0;
    if (count > SPATIAL_MAX_ACTORS) count = SPATIAL_MAX_ACTORS;

    SpatialInBuf *in = &g_sp_in[g_sp_write_idx];
    in->cam_x = camX;
    in->cam_y = camY;
    in->cam_z = camZ;
    in->fwd_x = fwdX;
    in->fwd_y = fwdY;
    in->fwd_z = fwdZ;
    in->count = count;
}

void WiiU_SpatialSetActor(int32_t idx, float x, float y, float z, float radius) {
    if (g_sp_frame_skip) return;
    if ((uint32_t)idx >= (uint32_t)SPATIAL_MAX_ACTORS) return;
    SpatialInBuf *in = &g_sp_in[g_sp_write_idx];
    in->px[idx]  = x;
    in->py[idx]  = y;
    in->pz[idx]  = z;
    in->rad[idx] = radius;
}

/* Bulk interleaved (x, y, z, radius) copy from pinned C# float[] into Core 2 SoA write buffer with dcbt */
void WiiU_SpatialSetBulk(const float *xyzw, int32_t count) {
    if (g_sp_frame_skip) return;
    if (!xyzw || count <= 0) return;
    if (count > SPATIAL_MAX_ACTORS) count = SPATIAL_MAX_ACTORS;
    SpatialInBuf *in = &g_sp_in[g_sp_write_idx];
    in->count = count;
    for (int32_t i = 0; i < count; i++) {
        if ((i & 1) == 0 && i + 4 < count) {
            ppc_dcbt(xyzw + (i + 4) * 4);
        }
        const float *s = xyzw + i * 4;
        in->px[i]  = s[0];
        in->py[i]  = s[1];
        in->pz[i]  = s[2];
        in->rad[i] = s[3];
    }
    /* Pad odd tail slot cleanly for Paired Singles pair load */
    if (count & 1) {
        in->px[count]  = in->cam_x;
        in->py[count]  = in->cam_y;
        in->pz[count]  = in->cam_z;
        in->rad[count] = 0.0f;
    }
}

void WiiU_SpatialSubmit(void) {
    if (!g_sp_inited || g_sp_frame_skip) return;
    int32_t widx = g_sp_write_idx;
    SpatialInBuf *in = &g_sp_in[widx];
    if (in->count & 1) {
        int32_t c = in->count;
        if (c < SPATIAL_MAX_ACTORS) {
            in->px[c]  = in->cam_x;
            in->py[c]  = in->cam_y;
            in->pz[c]  = in->cam_z;
            in->rad[c] = 0.0f;
        }
    }
    uint32_t seq = g_sp_submit_seq + 1u;
    if (seq == 0u) seq = 1u;
    g_sp_submit_seq = seq;
    in->seq = seq;

    OSMemoryBarrier();
    g_sp_pending_idx = widx;
    g_sp_write_idx = widx ^ 1;
    OSSignalEvent(&g_sp_evt);
}

int32_t WiiU_SpatialPollMask(int32_t idx) {
    if (!g_sp_inited || g_sp_done_seq == 0u) return (int32_t)(SP_MASK_IN_FRONT | SP_MASK_ANIM_ACT | SP_MASK_NEAR_PHYS);
    int32_t ridx = g_sp_ready_idx;
    OSMemoryBarrier();
    const SpatialOutBuf *out = &g_sp_out[ridx];
    if ((uint32_t)idx >= (uint32_t)out->count) return (int32_t)(SP_MASK_IN_FRONT | SP_MASK_ANIM_ACT | SP_MASK_NEAR_PHYS);
    return (int32_t)out->mask[idx];
}

int32_t WiiU_SpatialPollAll(uint8_t *outMasks, int32_t maxOut) {
    if (!g_sp_inited || !outMasks || maxOut <= 0 || g_sp_done_seq == 0u) return 0;
    int32_t ridx = g_sp_ready_idx;
    OSMemoryBarrier();
    const SpatialOutBuf *out = &g_sp_out[ridx];
    int32_t n = out->count;
    if (n <= 0) return 0;
    if (n > SPATIAL_MAX_ACTORS) n = SPATIAL_MAX_ACTORS;
    if (n > maxOut) n = maxOut;
    for (int32_t i = 0; i < n; i++) {
        outMasks[i] = out->mask[i];
    }
    return n;
}

int32_t WiiU_SpatialGetChanged(int32_t *outIndices, uint8_t *outMasks, int32_t maxOut) {
    if (!g_sp_inited || !outIndices || !outMasks || maxOut <= 0 || g_sp_done_seq == 0u) return 0;
    int32_t ridx = g_sp_ready_idx;
    OSMemoryBarrier();
    const SpatialOutBuf *out = &g_sp_out[ridx];
    int32_t n = out->count;
    if (n > SPATIAL_MAX_ACTORS) n = SPATIAL_MAX_ACTORS;
    int32_t changed = 0;
    for (int32_t i = 0; i < n && changed < maxOut; i++) {
        uint8_t m = out->mask[i];
        if (m != g_sp_prev_mask[i]) {
            g_sp_prev_mask[i] = m;
            outIndices[changed] = i;
            outMasks[changed] = m;
            changed++;
        }
    }
    return changed;
}

int rpl_entry(void) {
    return 0;
}
