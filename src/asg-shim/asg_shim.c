#define _GNU_SOURCE
#include <dlfcn.h>
#include <fcntl.h>
#include <pthread.h>
#include <stdatomic.h>
#include <stddef.h>
#include <stdint.h>
#include <string.h>
#include <time.h>
#include <unistd.h>
#include <sys/mman.h>
#include <android/log.h>

typedef int (*write_fully_fn)(void*, const void*, size_t);
typedef const void* (*read_fully_fn)(void*, void*, size_t);
typedef const void* (*commit_read_fn)(void*, size_t, void*, size_t);
typedef unsigned char* (*alloc_fn)(void*, size_t);
typedef void* (*alloc_buf_fn)(void*, size_t);
typedef int (*flush_fn)(void*);
typedef void (*void_self_fn)(void*);
typedef uint32_t (*rb_avail_read_fn)(const void*, const void*);
typedef long (*rb_write_fn)(void*, const void*, uint32_t, uint32_t);
typedef void (*rb_yield_fn)(void);

static alloc_buf_fn     g_orig_allocBuffer = NULL;
static write_fully_fn   g_orig_wf = NULL;
static write_fully_fn   g_orig_wfa = NULL;
static read_fully_fn    g_orig_rf = NULL;
static commit_read_fn   g_orig_crf = NULL;
static flush_fn         g_orig_flush = NULL;
static void_self_fn     g_orig_notifyAvailable = NULL;
static void_self_fn     g_orig_ensureType3 = NULL;
static void_self_fn     g_orig_ensureType1 = NULL;
static rb_avail_read_fn g_rb_avail_read = NULL;
static rb_write_fn      g_rb_write = NULL;
static rb_yield_fn      g_rb_yield = NULL;
static atomic_int       g_logged_ext = 0;

// PM QoS (/dev/cpu_dma_latency = 0) intentionally disabled: pinning all 8 vCPUs in
// active VMRUN polling prevents ACPI C1 HLT and amplifies AEHD v2.2 NPT zap IPI contention.
static inline void qos_maybe_boost(size_t flushed_bytes) { (void)flushed_bytes; }
static inline void qos_release(void) {}

static inline void cpu_pause(void) {
#if defined(__x86_64__) || defined(__i386__)
    __builtin_ia32_pause();
#else
    if (g_rb_yield) g_rb_yield();
#endif
}

// Disable Android 14 gfxstream guest HealthMonitor ("ProcessSysInfo" thread):
// libvulkan_enc.so wraps every single Vulkan API call with WATCHDOG_BUILDER(mHealthMonitor),
// causing 100% CPU burn in ProcessSysInfo + heavy scudo/mutex contention on RHIThread.
// Verified null-safe in both libOpenglSystemCommon_real.so and libvulkan_enc.so.
void* _Z22getGlobalHealthMonitorv(void) {
    return NULL;
}

// Interpose HostConnection::queryAndSetAsyncUnmapBuffer -> enable async unmap & flush.
// Verified offset from libOpenglSystemCommon.so@0x104ea: movb $0x1, 0x25f(%rbx)
void _ZN14HostConnection27queryAndSetAsyncUnmapBufferEP24ExtendedRCEncoderContext(void* self, void* rcEnc) {
    (void)self;
    if (rcEnc) {
        *(uint8_t*)((char*)rcEnc + 0x25f) = 1;
        if (atomic_exchange(&g_logged_ext, 1) == 0) {
            __android_log_print(ANDROID_LOG_INFO, "ASG_FAST",
                "Active (AsyncUnmapBuffer=1, SyncBufferData=0, HealthMonitor=0, ZeroAllocASG=1, Type1ChunkWF=1)");
        }
    }
}

// Interpose HostConnection::queryAndSetSyncBufferData -> disable forced sync glBufferDataSyncAEMU.
// Verified offset from libOpenglSystemCommon.so@0x10fda: movb $0x1, 0x26a(%rbx)
void _ZN14HostConnection25queryAndSetSyncBufferDataEP24ExtendedRCEncoderContext(void* self, void* rcEnc) {
    (void)self;
    if (rcEnc) {
        *(uint8_t*)((char*)rcEnc + 0x26a) = 0;
    }
}

// Zero-malloc, zero-atrace PLT interposers for AddressSpaceStream hot path methods.
// Exact offsets verified against Android 14 libOpenglSystemCommon_real.so via llvm-objdump:
//   0x80: m_tmpBuf, 0x90: m_tmpBufXferSize, 0x98: m_usingTmpBuf, 0xa0: m_readBuf,
//   0xc0: to_host, 0xd0: host_state, 0xd8: ring_config, 0xe0: to_host_large_xfer.ring,
//   0xe8: to_host_large_xfer.view, 0x128: m_writeBuffer, 0x130: m_writeStart,
//   0x138: m_writeStep, 0x148: m_backoffIters, 0x150: m_backoffFactor.
void _ZN18AddressSpaceStream19ensureType3FinishedEv(void* self) {
    if (__builtin_expect(g_rb_avail_read != NULL, 1)) {
        void* large_ring = *(void**)((char*)self + 0xe0);
        void* large_view = (char*)self + 0xe8;
        if (__builtin_expect(g_rb_avail_read(large_ring, large_view) == 0u, 1)) {
            return;
        }
    }
    if (g_orig_ensureType3) {
        g_orig_ensureType3(self);
    }
}

void _ZN18AddressSpaceStream19ensureType1FinishedEv(void* self) {
    if (__builtin_expect(g_rb_avail_read == NULL, 0)) {
        if (g_orig_ensureType1) g_orig_ensureType1(self);
        return;
    }
    void* to_host = *(void**)((char*)self + 0xc0);
    uint32_t* ring_cfg = *(uint32_t**)((char*)self + 0xd8);
    uint32_t avail = g_rb_avail_read(to_host, NULL);
    while (avail != 0u) {
        if (__atomic_load_n(&ring_cfg[6], __ATOMIC_ACQUIRE) == 1u) {
            return;
        }
        uint64_t iters = ++(*(uint64_t*)((char*)self + 0x148));
        if (iters > 50000000ULL) {
            uint64_t bf = *(uint64_t*)((char*)self + 0x150);
            usleep((useconds_t)bf);
            if (iters >= 100000000ULL) {
                bf = (bf * 2ULL >= 1000ULL) ? 1000ULL : (bf * 2ULL);
                *(uint64_t*)((char*)self + 0x150) = bf;
                *(uint64_t*)((char*)self + 0x148) = 50000000ULL;
            }
        } else {
            cpu_pause();
        }
        avail = g_rb_avail_read(to_host, NULL);
    }
}

static inline void wait_type1_slot_free(void* self, void* to_host, uint32_t* host_state,
                                        uint32_t* ring_cfg, uint32_t max_avail) {
    while (__builtin_expect(g_rb_avail_read(to_host, NULL) >= max_avail, 0)) {
        if (__atomic_load_n(&ring_cfg[6], __ATOMIC_ACQUIRE) == 1u) return;
        uint32_t hs = __atomic_load_n(host_state, __ATOMIC_ACQUIRE);
        if (hs != 1u && hs != 4u && g_orig_notifyAvailable) {
            g_orig_notifyAvailable(self);
        }
        cpu_pause();
    }
}

void _ZN18AddressSpaceStream10type1WriteEjm(void* self, uint32_t bufferOffset, size_t size) {
    _ZN18AddressSpaceStream19ensureType3FinishedEv(self);

    void* to_host = *(void**)((char*)self + 0xc0);
    uint32_t* host_state = *(uint32_t**)((char*)self + 0xd0);
    uint32_t* ring_cfg = *(uint32_t**)((char*)self + 0xd8);

    uint32_t buf_size = ring_cfg[0];
    uint32_t flush_int = ring_cfg[1];
    uint32_t slots = flush_int ? (buf_size / flush_int) : 1u;
    uint32_t max_avail = (slots >= 2u) ? ((slots - 1u) * 8u) : 8u;

    wait_type1_slot_free(self, to_host, host_state, ring_cfg, max_avail);

    struct { uint32_t offset; uint32_t size; } xfer = { bufferOffset, (uint32_t)size };
    size_t written = 0;
    int notified = 0;
    while (written < sizeof(xfer)) {
        size_t rem = sizeof(xfer) - written;
        long n = g_rb_write(to_host, ((const uint8_t*)&xfer) + written, (uint32_t)rem, 1u);
        if (!notified) {
            uint32_t hs = __atomic_load_n(host_state, __ATOMIC_ACQUIRE);
            if (hs != 1u && hs != 4u && g_orig_notifyAvailable) {
                g_orig_notifyAvailable(self);
                notified = 1;
            }
        }
        if (__builtin_expect(n == 0, 0)) {
            uint64_t iters = ++(*(uint64_t*)((char*)self + 0x148));
            if (iters > 50000000ULL) {
                uint64_t bf = *(uint64_t*)((char*)self + 0x150);
                usleep((useconds_t)bf);
                if (iters >= 100000000ULL) {
                    bf = (bf * 2ULL >= 1000ULL) ? 1000ULL : (bf * 2ULL);
                    *(uint64_t*)((char*)self + 0x150) = bf;
                    *(uint64_t*)((char*)self + 0x148) = 50000000ULL;
                }
            } else {
                cpu_pause();
            }
        }
        written += (size_t)n * rem;
        if (__atomic_load_n(&ring_cfg[6], __ATOMIC_ACQUIRE) == 1u) return;
    }

    if (__builtin_expect(__atomic_load_n(host_state, __ATOMIC_ACQUIRE) != 4u, 0)) {
        if (g_orig_notifyAvailable) g_orig_notifyAvailable(self);
    }
}

static void* fast_allocBuffer(void* self, size_t minSize) {
    void* read_buf = *(void**)((char*)self + 0xa0);
    uint32_t write_step = *(uint32_t*)((char*)self + 0x138);
    uint8_t using_tmp = *(uint8_t*)((char*)self + 0x98);
    if (__builtin_expect(read_buf != NULL && !using_tmp && minSize <= (size_t)write_step, 1)) {
        _ZN18AddressSpaceStream19ensureType3FinishedEv(self);
        return *(void**)((char*)self + 0x130);
    }
    return g_orig_allocBuffer(self, minSize);
}

typedef struct {
    void* self;
    unsigned char* last_buf;
    size_t last_off;
    uint32_t last_op;
    size_t tail_rem;
} StreamState;

#define MAX_STREAM_STATES 16
static __thread StreamState g_states[MAX_STREAM_STATES];
static __thread int g_in_crf = 0;

static StreamState* get_state(void* self) {
    for (int i = 0; i < MAX_STREAM_STATES; i++) {
        if (g_states[i].self == self) return &g_states[i];
    }
    for (int i = 0; i < MAX_STREAM_STATES; i++) {
        if (g_states[i].self == NULL) {
            g_states[i].self = self;
            return &g_states[i];
        }
    }
    // Prefer reusing a slot with no in-flight split packet (tail_rem == 0).
    for (int i = 0; i < MAX_STREAM_STATES; i++) {
        if (g_states[i].tail_rem == 0) {
            memset(&g_states[i], 0, sizeof(g_states[i]));
            g_states[i].self = self;
            return &g_states[i];
        }
    }
    StreamState* s = &g_states[0];
    memset(s, 0, sizeof(*s));
    s->self = self;
    return s;
}

static int is_mid_gl_packet_o1(void* self, StreamState* st,
                               size_t* out_used, size_t* out_new_tail_rem) {
    *out_new_tail_rem = 0;
    unsigned char* buf = *(unsigned char**)((char*)self + 0x08);
    if (!buf) { *out_used = 0; return 0; }
    size_t bufsize = *(size_t*)((char*)self + 0x18);
    size_t mfree   = *(size_t*)((char*)self + 0x20);
    if (mfree >= bufsize) { *out_used = 0; return 0; }
    size_t used = bufsize - mfree;
    *out_used = used;

    size_t off = 0;
    uint32_t last_op = 0;
    if (buf == st->last_buf && st->last_off <= used) {
        off = st->last_off;
        last_op = st->last_op;
    } else {
        st->last_buf = buf;
        st->last_off = 0;
        if (st->tail_rem > 0) {
            if (used < st->tail_rem) {
                size_t rem = st->tail_rem - used;
                if (rem + 64 <= mfree) return 1;
                *out_new_tail_rem = rem;
                return 0;
            }
            off = st->tail_rem;
            st->tail_rem = 0;
            st->last_off = off;
        }
    }

    while (off + 8 <= used) {
        uint32_t opcode, pkt_len;
        memcpy(&opcode, buf + off, 4);
        memcpy(&pkt_len, buf + off + 4, 4);
        last_op = opcode;
        if (pkt_len < 8 || pkt_len > 64u * 1024u * 1024u) {
            st->last_off = 0;
            st->tail_rem = 0;
            return 0;
        }
        if (off + pkt_len > used) {
            st->last_off = off;
            st->last_op = opcode;
            if (opcode >= 0x400 && opcode <= 0x1000) {
                size_t rem = (off + pkt_len) - used;
                if (rem + 64 <= mfree) return 1;
                *out_new_tail_rem = rem;
            }
            return 0;
        }
        off += pkt_len;
    }
    st->last_off = off;
    st->last_op = last_op;
    return 0;
}

static int fast_flush(void* self) {
    uint8_t using_tmp = *(uint8_t*)((char*)self + 0x98);
    StreamState* st = get_state(self);
    size_t used = 0, new_tail_rem = 0;
    if (!using_tmp && is_mid_gl_packet_o1(self, st, &used, &new_tail_rem)) {
        return 0;
    }
    if (used > 0) {
        qos_maybe_boost(used);
    }
    st->last_buf = NULL;
    st->last_off = 0;
    st->tail_rem = new_tail_rem;
    return g_orig_flush(self);
}

static int try_write_type1_chunked(void* self, const void* buf, size_t len) {
    if (!g_rb_avail_read || !g_rb_write || len == 0 || len > 262144u) {
        return 0;
    }
    uint32_t* ring_cfg = *(uint32_t**)((char*)self + 0xd8);
    unsigned char* write_buf = *(unsigned char**)((char*)self + 0x128);
    unsigned char* write_start = *(unsigned char**)((char*)self + 0x130);
    uint32_t write_step = *(uint32_t*)((char*)self + 0x138);
    if (!ring_cfg || !write_buf || !write_start || write_step == 0) {
        return 0;
    }
    uint32_t buf_size = ring_cfg[0];
    uint32_t flush_int = ring_cfg[1];
    uint32_t xfer_mode = ring_cfg[4];
    if (xfer_mode != 1u || flush_int == 0 || flush_int != write_step || buf_size < flush_int * 2u) {
        return 0;
    }
    void* to_host = *(void**)((char*)self + 0xc0);
    uint32_t* host_state = *(uint32_t**)((char*)self + 0xd0);
    uint32_t slots = buf_size / flush_int;
    uint32_t max_avail = (slots >= 2u) ? ((slots - 1u) * 8u) : 8u;

    _ZN18AddressSpaceStream19ensureType3FinishedEv(self);

    const uint8_t* src = (const uint8_t*)buf;
    size_t rem = len;
    while (rem > 0) {
        size_t chunk = (rem > (size_t)flush_int) ? (size_t)flush_int : rem;
        // Ensure write_start slot is no longer in flight before overwriting it.
        wait_type1_slot_free(self, to_host, host_state, ring_cfg, max_avail);
        if (__atomic_load_n(&ring_cfg[6], __ATOMIC_ACQUIRE) == 1u) return 1;

        memcpy(write_start, src, chunk);
        uint32_t offset = (uint32_t)(write_start - write_buf);
        _ZN18AddressSpaceStream10type1WriteEjm(self, offset, chunk);

        write_start += flush_int;
        if (write_start == write_buf + buf_size) {
            write_start = write_buf;
        }
        *(unsigned char**)((char*)self + 0x130) = write_start;

        src += chunk;
        rem -= chunk;
    }
    return 1;
}

static int buffered_write_impl(void* self, const void* buf, size_t len, int is_async) {
    if (len == 0) return 0;
    uint8_t using_tmp = *(uint8_t*)((char*)self + 0x98);
    unsigned char* mbuf = *(unsigned char**)((char*)self + 0x08);
    size_t bufsize = *(size_t*)((char*)self + 0x18);
    size_t mfree = *(size_t*)((char*)self + 0x20);
    StreamState* st = get_state(self);

    size_t max_buf_write = bufsize / 2;
    if (max_buf_write > 131072) max_buf_write = 131072;

    int can_buffer = 0;
    if (!using_tmp && bufsize > 0 && len <= max_buf_write) {
        if (mbuf && len <= mfree) {
            can_buffer = 1;
        } else if (!mbuf && st->tail_rem >= len) {
            // Continuing a split GL packet in a fresh m_buf avoids Type-3 VMEXIT.
            can_buffer = 1;
        }
    }

    if (can_buffer) {
        void** vtbl = *(void***)self;
        alloc_fn do_alloc = (alloc_fn)vtbl[0x50 / sizeof(void*)];
        unsigned char* dst = do_alloc(self, len);
        if (dst) {
            memcpy(dst, buf, len);
            return 0;
        }
    }

    if (!using_tmp && mbuf && g_orig_flush) {
        if (mfree < bufsize) {
            size_t used = bufsize - mfree;
            if (st->tail_rem > 0) {
                st->tail_rem = (used >= st->tail_rem) ? 0 : (st->tail_rem - used);
            }
            st->last_buf = NULL;
            st->last_off = 0;
            qos_maybe_boost(used);
            g_orig_flush(self);
        }
    }
    if (st->tail_rem > 0) {
        st->tail_rem = (len >= st->tail_rem) ? 0 : (st->tail_rem - len);
    }
    if (try_write_type1_chunked(self, buf, len)) {
        return 0;
    }
    qos_maybe_boost(len);
    write_fully_fn orig = is_async ? g_orig_wfa : g_orig_wf;
    return orig(self, buf, len);
}

static int fast_writeFully(void* self, const void* buf, size_t len) {
    if (len == 0) return 0;
    // Never defer synchronous writeFully without flushing: flush any buffered
    // bytes first, then send immediately via Type-1 chunks (avoiding Type-3
    // ensureType1Finished() pipeline drain barriers for packets <= 256 KB).
    uint8_t using_tmp = *(uint8_t*)((char*)self + 0x98);
    unsigned char* mbuf = *(unsigned char**)((char*)self + 0x08);
    size_t bufsize = *(size_t*)((char*)self + 0x18);
    size_t mfree = *(size_t*)((char*)self + 0x20);
    StreamState* st = get_state(self);
    if (!using_tmp && mbuf && g_orig_flush && mfree < bufsize) {
        size_t used = bufsize - mfree;
        if (st->tail_rem > 0) {
            st->tail_rem = (used >= st->tail_rem) ? 0 : (st->tail_rem - used);
        }
        st->last_buf = NULL;
        st->last_off = 0;
        g_orig_flush(self);
    }
    if (st->tail_rem > 0) {
        st->tail_rem = (len >= st->tail_rem) ? 0 : (st->tail_rem - len);
    }
    if (try_write_type1_chunked(self, buf, len)) {
        return 0;
    }
    return g_orig_wf(self, buf, len);
}

static int fast_writeFullyAsync(void* self, const void* buf, size_t len) {
    return buffered_write_impl(self, buf, len, 1);
}

static const void* fast_commitAndRead(void* self, size_t size, void* buf, size_t len) {
    StreamState* st = get_state(self);
    st->last_buf = NULL;
    st->last_off = 0;
    st->tail_rem = 0;
    qos_maybe_boost(size);
    g_in_crf = 1;
    const void* ret = g_orig_crf(self, size, buf, len);
    g_in_crf = 0;
    return ret;
}

static const void* fast_readFully(void* self, void* buf, size_t len) {
    if (!g_in_crf && g_orig_flush) {
        unsigned char* mbuf = *(unsigned char**)((char*)self + 0x08);
        size_t bufsize = *(size_t*)((char*)self + 0x18);
        size_t mfree   = *(size_t*)((char*)self + 0x20);
        StreamState* st = get_state(self);
        if (mbuf && mfree < bufsize) {
            st->last_buf = NULL;
            st->last_off = 0;
            st->tail_rem = 0;
            g_orig_flush(self);
        }
    }
    return g_orig_rf(self, buf, len);
}

__attribute__((destructor))
static void asg_fast_dtor(void) {
    qos_release();
}

__attribute__((constructor))
static void asg_fast_ctor(void) {
    void* h = dlopen("libOpenglSystemCommon_real.so", RTLD_NOW | RTLD_NOLOAD);
    if (!h) h = dlopen("libOpenglSystemCommon_real.so", RTLD_NOW);
    if (!h) return;

    g_orig_notifyAvailable = (void_self_fn)dlsym(h, "_ZN18AddressSpaceStream15notifyAvailableEv");
    g_orig_ensureType3     = (void_self_fn)dlsym(h, "_ZN18AddressSpaceStream19ensureType3FinishedEv");
    g_orig_ensureType1     = (void_self_fn)dlsym(h, "_ZN18AddressSpaceStream19ensureType1FinishedEv");
    g_rb_avail_read        = (rb_avail_read_fn)dlsym(h, "ring_buffer_available_read");
    g_rb_write             = (rb_write_fn)dlsym(h, "ring_buffer_write");
    g_rb_yield             = (rb_yield_fn)dlsym(h, "ring_buffer_yield");

    void** ztv = (void**)dlsym(h, "_ZTV18AddressSpaceStream");
    if (!ztv) return;
    void** vtbl = ztv + 2;
    g_orig_allocBuffer = (alloc_buf_fn)vtbl[0x08 / sizeof(void*)];
    g_orig_rf          = (read_fully_fn)vtbl[0x18 / sizeof(void*)];
    g_orig_crf         = (commit_read_fn)vtbl[0x20 / sizeof(void*)];
    g_orig_wf          = (write_fully_fn)vtbl[0x30 / sizeof(void*)];
    g_orig_wfa         = (write_fully_fn)vtbl[0x38 / sizeof(void*)];
    g_orig_flush       = (flush_fn)vtbl[0x58 / sizeof(void*)];

    long pg = sysconf(_SC_PAGESIZE);
    uintptr_t start = ((uintptr_t)vtbl) & ~((uintptr_t)pg - 1);
    uintptr_t end   = (((uintptr_t)(vtbl + 14)) + (uintptr_t)pg - 1) & ~((uintptr_t)pg - 1);
    if (mprotect((void*)start, end - start, PROT_READ | PROT_WRITE) == 0) {
        if (g_orig_allocBuffer && g_rb_avail_read) {
            vtbl[0x08 / sizeof(void*)] = (void*)fast_allocBuffer;
        }
        vtbl[0x18 / sizeof(void*)] = (void*)fast_readFully;
        vtbl[0x20 / sizeof(void*)] = (void*)fast_commitAndRead;
        vtbl[0x30 / sizeof(void*)] = (void*)fast_writeFully;
        vtbl[0x38 / sizeof(void*)] = (void*)fast_writeFullyAsync;
        vtbl[0x58 / sizeof(void*)] = (void*)fast_flush;
        mprotect((void*)start, end - start, PROT_READ);
    }
}
