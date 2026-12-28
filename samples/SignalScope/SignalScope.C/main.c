// 2026-12-28, 1.0
// SignalScope sample (C side), mirrors SignalScope.Source and SignalScope.View:
//   SignalScope.C.exe --role source --name synchrotron.signalscope.demo
//   SignalScope.C.exe --role view   --name synchrotron.signalscope.demo
// Protocol and byte layouts are identical to the C# peers (see README.md).

#include <math.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <windows.h>
#include "synchrotron.h"

#define OP_FRAME_READY       1u
#define OP_FRAME_CONSUMED    2u
#define OP_SET_GAIN          3u
#define OP_MEASUREMENT_READY 4u
#define OP_SHUTDOWN          5u
#define OP_REPLY             0xFFFFFFFFu

#define CHANNELS            2
#define SAMPLES_PER_CHANNEL 128
#define CHANNEL_BYTES       (SAMPLES_PER_CHANNEL * 4)
#define RECORD_REF_BYTES    16
#define FRAME_PAYLOAD_BYTES (4 + CHANNELS * RECORD_REF_BYTES) /* 36 */
#define MEASUREMENT_BYTES   20

#define RING_BYTES       16384
#define REGION_BYTES     32768
#define MAX_TOTAL_BYTES  65536ULL
#define PROBE_RENT_BYTES 8192

#define FRAME_PERIOD_MS    100
#define SOURCE_FRAME_LIMIT 40
#define VIEW_FRAME_LIMIT   30
#define WAIT_MS            20000
#define REPLY_WAIT_MS      3000
#define MEASUREMENT_FRAME  3
#define GAIN_FRAME         12
#define REQUESTED_GAIN     150
#define REPORT_EVERY       5
#define MAX_PROBE_RENTS    1000

#define PI 3.14159265358979323846

static int g_failures = 0;

static const char* LEVELS[8] = {
    "\xE2\x96\x81", "\xE2\x96\x82", "\xE2\x96\x83", "\xE2\x96\x84",
    "\xE2\x96\x85", "\xE2\x96\x86", "\xE2\x96\x87", "\xE2\x96\x88"
};

static void check(int condition, const char* what)
{
    if (!condition) {
        printf("[c] FAIL %s\n", what);
        g_failures++;
    }
}

static void check_status(int32_t actual, int32_t want, const char* what)
{
    if (actual != want) {
        printf("[c] FAIL %s: got %d want %d\n", what, actual, want);
        g_failures++;
    }
}

// ---------------------------------------------------------------- little-endian helpers

static void w_i32(uint8_t* p, int32_t v) { memcpy(p, &v, 4); }
static int32_t r_i32(const uint8_t* p) { int32_t v; memcpy(&v, p, 4); return v; }
static void w_i64(uint8_t* p, int64_t v) { memcpy(p, &v, 8); }
static int64_t r_i64(const uint8_t* p) { int64_t v; memcpy(&v, p, 8); return v; }
static void w_f32(uint8_t* p, float v) { memcpy(p, &v, 4); }
static float r_f32(const uint8_t* p) { float v; memcpy(&v, p, 4); return v; }

static int send_command(syn_handle ch, uint32_t opcode, const uint8_t* payload, int32_t length)
{
    int32_t st = syn_write_command(ch, opcode, payload, length);
    if (st != SYN_OK) {
        check_status(st, SYN_OK, "write command");
        return 0;
    }
    return 1;
}

static void write_reply(syn_handle ch, int64_t value)
{
    uint8_t payload[8];
    w_i64(payload, value);
    int32_t st = syn_write_command(ch, OP_REPLY, payload, 8);
    if (st != SYN_OK)
        check_status(st, SYN_OK, "write reply");
}

static void print_properties(syn_handle ch, const char* tag)
{
    int32_t role = -1, alive = -1, mapped = -1, ring = -1, owned = -1;
    int32_t write_free = -1, write_pending = -1, read_pending = -1, max_payload = -1;
    uint32_t pid = 0;
    uint64_t max_total = 0, allocated = 0;
    syn_options opts;

    syn_get_role(ch, &role);
    syn_get_alive(ch, &alive);
    syn_get_mapped_region_count(ch, &mapped);
    syn_get_ring_bytes(ch, &ring);
    syn_get_opener_pid(ch, &pid);
    syn_get_max_total_bytes(ch, &max_total);
    syn_get_allocated_bytes(ch, &allocated);
    syn_get_owned_region_count(ch, &owned);
    syn_get_write_free_bytes(ch, &write_free);
    syn_get_write_pending_bytes(ch, &write_pending);
    syn_get_read_pending_bytes(ch, &read_pending);
    syn_get_max_payload_bytes(ch, &max_payload);
    syn_get_options(ch, &opts);

    printf("[c] %s role=%d alive=%d mapped=%d ring=%d openerPid=%u\n",
           tag, role, alive, mapped, ring, (unsigned)pid);
    printf("[c] %s maxTotal=%llu allocated=%llu owned=%d\n",
           tag, (unsigned long long)max_total, (unsigned long long)allocated, owned);
    printf("[c] %s writeFree=%d writePending=%d readPending=%d maxPayload=%d\n",
           tag, write_free, write_pending, read_pending, max_payload);
    printf("[c] %s options ring=%d region=%d mainData=%d autoGrow=%d maxTotal=%llu\n",
           tag, opts.ring_bytes, opts.region_bytes, opts.main_data_bytes, opts.auto_grow,
           (unsigned long long)opts.max_total_bytes);
}

static void build_spark(const uint8_t* span, char* out, size_t out_capacity)
{
    const int columns = 32;
    size_t used = 0;
    int column;

    for (column = 0; column < columns; column++) {
        int from = column * SAMPLES_PER_CHANNEL / columns;
        int to = (column + 1) * SAMPLES_PER_CHANNEL / columns;
        double peak = 0.0;
        int i;
        if (to <= from)
            to = from + 1;
        for (i = from; i < to && i < SAMPLES_PER_CHANNEL; i++) {
            double a = fabs((double)r_f32(span + i * 4));
            if (a > peak)
                peak = a;
        }
        int level = (int)(peak * 7.0 / 1.5 + 0.5);
        if (level < 0)
            level = 0;
        if (level > 7)
            level = 7;
        size_t len = strlen(LEVELS[level]);
        if (used + len < out_capacity) {
            memcpy(out + used, LEVELS[level], len);
            used += len;
        }
    }
    out[used] = '\0';
}

// ---------------------------------------------------------------- source (creator)

static void fill_channel(uint8_t* p, int sequence, int gain_percent, int channel_b)
{
    double gain = gain_percent / 100.0;
    double phase = sequence * 0.18;
    int i;
    for (i = 0; i < SAMPLES_PER_CHANNEL; i++) {
        double t = i / (double)SAMPLES_PER_CHANNEL;
        double value = channel_b
            ? cos(2.0 * PI * (t * 3.0 + phase)) * 0.6 * gain
            : sin(2.0 * PI * (t * 2.0 + phase)) * gain;
        w_f32(p + i * 4, (float)value);
    }
}

static int wait_opener(syn_handle ch)
{
    DWORD start = GetTickCount();
    uint32_t pid = 0;
    while ((int)(GetTickCount() - start) < WAIT_MS) {
        if (syn_get_opener_pid(ch, &pid) == SYN_OK && pid != 0) {
            printf("[c] view connected pid=%u\n", (unsigned)pid);
            return 1;
        }
        Sleep(5);
    }
    return 0;
}

static void source_handle_measurement(syn_handle ch, const syn_record_ref* rec)
{
    syn_record_view view;
    int32_t st = syn_get_record(ch, rec, &view);
    check_status(st, SYN_OK, "get view measurement");
    if (st != SYN_OK)
        return;
    if (view.length != MEASUREMENT_BYTES) {
        check(0, "measurement record length");
        return;
    }

    int32_t frames_seen = r_i32(view.pointer);
    float rms_a = r_f32(view.pointer + 4);
    float rms_b = r_f32(view.pointer + 8);
    float peak_a = r_f32(view.pointer + 12);
    float peak_b = r_f32(view.pointer + 16);

    printf("[c] view measurement %u:%d len=%d frames=%d rmsA=%.2f rmsB=%.2f peakA=%.2f peakB=%.2f\n",
           (unsigned)rec->region_index, rec->offset, rec->length,
           frames_seen, rms_a, rms_b, peak_a, peak_b);
    check(frames_seen >= 1, "measurement frames seen");
    check(rms_a > 0 && rms_b > 0 && peak_a > 0 && peak_b > 0, "measurement values positive");

    int32_t mapped = 0;
    syn_get_mapped_region_count(ch, &mapped);
    printf("[c] mapped regions=%d (view region mapped on demand)\n", mapped);
    check(mapped >= 2, "view region mapped");
}

static int source_send_frame(syn_handle ch, int sequence, int gain_percent, uint32_t* out_batch)
{
    uint32_t batch = 0;
    syn_record_ref a, b;
    syn_record_view view_a, view_b;
    int32_t st;

    st = syn_begin_batch(ch, &batch);
    if (st != SYN_OK) {
        check_status(st, SYN_OK, "begin batch");
        return 0;
    }

    st = syn_rent_batch(ch, batch, CHANNEL_BYTES, &a, &view_a);
    if (st != SYN_OK) {
        check_status(st, SYN_OK, "rent channel A");
        return 0;
    }

    st = syn_rent_batch(ch, batch, CHANNEL_BYTES, &b, &view_b);
    if (st != SYN_OK) {
        check_status(st, SYN_OK, "rent channel B");
        return 0;
    }

    check(view_a.length == CHANNEL_BYTES && view_b.length == CHANNEL_BYTES, "channel view length");
    fill_channel(view_a.pointer, sequence, gain_percent, 0);
    fill_channel(view_b.pointer, sequence, gain_percent, 1);

    uint8_t payload[FRAME_PAYLOAD_BYTES];
    w_i32(payload, sequence);
    memcpy(payload + 4, &a, RECORD_REF_BYTES);
    memcpy(payload + 20, &b, RECORD_REF_BYTES);

    st = syn_write_command(ch, OP_FRAME_READY, payload, FRAME_PAYLOAD_BYTES);
    if (st != SYN_OK) {
        check_status(st, SYN_OK, "write frame ready");
        return 0;
    }

    if (sequence % REPORT_EVERY == 0) {
        int32_t free_bytes = 0;
        syn_get_write_free_bytes(ch, &free_bytes);
        printf("[c] frame %03d written: A=%u:%d B=%u:%d free=%d B\n",
               sequence, (unsigned)a.region_index, a.offset,
               (unsigned)b.region_index, b.offset, free_bytes);
    }

    *out_batch = batch;
    return 1;
}

static int source_session(syn_handle ch)
{
    DWORD start = GetTickCount();
    DWORD next_frame_at = start;
    int gain_percent = 100;
    int sequence = 0;
    int frame_outstanding = 0;
    uint32_t outstanding_batch = 0;
    int idempotent_checked = 0;
    int released = 0;
    int shutdown = 0;
    uint8_t buf[64];

    while (!shutdown && (int)(GetTickCount() - start) < WAIT_MS && sequence < SOURCE_FRAME_LIMIT) {
        for (;;) {
            uint32_t opcode = 0;
            int32_t len = 0;
            int32_t st = syn_read_command(ch, buf, (int32_t)sizeof(buf), &opcode, &len);
            if (st == SYN_EMPTY)
                break;
            if (st != SYN_OK) {
                check_status(st, SYN_OK, "read command");
                break;
            }

            if (opcode == OP_FRAME_CONSUMED) {
                int ack_sequence = r_i32(buf);
                check(frame_outstanding && ack_sequence == sequence - 1, "frame consumed sequence");
                if (frame_outstanding) {
                    check_status(syn_release_batch(ch, outstanding_batch), SYN_OK, "release batch");
                    if (!idempotent_checked) {
                        // Idempotent: releasing an already released batch still returns SYN_OK.
                        check_status(syn_release_batch(ch, outstanding_batch), SYN_OK, "release batch idempotent");
                        idempotent_checked = 1;
                    }
                    frame_outstanding = 0;
                    released++;
                    if (released == 1 || released % REPORT_EVERY == 0) {
                        uint64_t allocated = 0;
                        int32_t owned = 0;
                        syn_get_allocated_bytes(ch, &allocated);
                        syn_get_owned_region_count(ch, &owned);
                        printf("[c] batch released (%d frames), allocated=%llu owned=%d\n",
                               released, (unsigned long long)allocated, owned);
                    }
                }
            } else if (opcode == OP_SET_GAIN) {
                int gain = r_i32(buf);
                if (gain < 10)
                    gain = 10;
                if (gain > 400)
                    gain = 400;
                gain_percent = gain;
                printf("[c] gain set to %d%%\n", gain_percent);
            } else if (opcode == OP_MEASUREMENT_READY) {
                syn_record_ref rec;
                memcpy(&rec, buf, RECORD_REF_BYTES);
                source_handle_measurement(ch, &rec);
                write_reply(ch, 1);
            } else if (opcode == OP_SHUTDOWN) {
                printf("[c] shutdown requested\n");
                write_reply(ch, 1);
                shutdown = 1;
            } else {
                printf("[c] ignore unknown opcode=%u\n", (unsigned)opcode);
            }

            if (shutdown)
                break;
        }
        if (shutdown)
            break;

        DWORD now = GetTickCount();
        if (!frame_outstanding && (int)(now - next_frame_at) >= 0) {
            if (source_send_frame(ch, sequence, gain_percent, &outstanding_batch)) {
                frame_outstanding = 1;
                sequence++;
                next_frame_at = now + FRAME_PERIOD_MS;
            } else {
                return 6;
            }
        }

        Sleep(1);
    }

    if (frame_outstanding) {
        printf("[c] release outstanding batch at session end\n");
        syn_release_batch(ch, outstanding_batch);
    }

    if (!shutdown) {
        printf("[c] view did not request shutdown in time\n");
        return 5;
    }

    printf("[c] session finished: %d frames sent, %d batches released\n", sequence, released);
    return 0;
}

static void source_capacity_probe(syn_handle ch)
{
    uint64_t allocated = 0;
    int32_t owned = 0;
    uint32_t batch = 0;
    int rented = 0;
    int32_t last = SYN_OK;

    syn_get_allocated_bytes(ch, &allocated);
    syn_get_owned_region_count(ch, &owned);
    printf("[c] capacity probe: maxTotal=%llu region=%d allocated=%llu owned=%d\n",
           (unsigned long long)MAX_TOTAL_BYTES, REGION_BYTES, (unsigned long long)allocated, owned);

    if (syn_begin_batch(ch, &batch) != SYN_OK) {
        check(0, "probe begin batch");
        return;
    }

    while (rented < MAX_PROBE_RENTS) {
        syn_record_ref rec;
        syn_record_view view;
        last = syn_rent_batch(ch, batch, PROBE_RENT_BYTES, &rec, &view);
        if (last != SYN_OK)
            break;
        rented++;
    }

    check_status(last, SYN_FULL, "probe reaches Full");
    syn_get_allocated_bytes(ch, &allocated);
    syn_get_owned_region_count(ch, &owned);
    printf("[c] probe rented %d x %d B then status=%d: allocated=%llu owned=%d\n",
           rented, PROBE_RENT_BYTES, last, (unsigned long long)allocated, owned);
    check(allocated == MAX_TOTAL_BYTES, "allocated reaches maxTotal");
    check(owned == 1, "owned temp region at maxTotal");

    check_status(syn_release_batch(ch, batch), SYN_OK, "probe release batch");
    check_status(syn_compact(ch), SYN_OK, "compact after probe");
    syn_get_allocated_bytes(ch, &allocated);
    syn_get_owned_region_count(ch, &owned);
    printf("[c] after compact: allocated=%llu owned=%d\n", (unsigned long long)allocated, owned);
    check(owned == 0, "compact reclaims idle temp regions");
    check(allocated == (uint64_t)REGION_BYTES, "allocated leaves view persistent region");
    check_status(syn_compact(ch), SYN_OK, "compact idempotent");
}

static int run_source(const char* name)
{
    syn_options opts;
    syn_handle ch = NULL;
    int32_t st;
    int rc;

    syn_default_options(&opts);
    opts.ring_bytes = RING_BYTES;
    opts.region_bytes = REGION_BYTES;
    opts.max_total_bytes = MAX_TOTAL_BYTES;
    opts.auto_grow = 1;

    st = syn_create((const uint8_t*)name, &opts, &ch);
    if (st != SYN_OK) {
        printf("[c] create failed -> %d\n", st);
        return 3;
    }

    printf("[c] segment created pid=%lu name=%s\n", (unsigned long)GetCurrentProcessId(), name);

    if (!wait_opener(ch)) {
        printf("[c] peer timeout\n");
        syn_destroy(ch);
        return 4;
    }

    print_properties(ch, "initial");
    rc = source_session(ch);
    if (rc == 0) {
        source_capacity_probe(ch);
        print_properties(ch, "final");
    }
    syn_destroy(ch);

    if (rc != 0)
        return rc;
    if (g_failures > 0) {
        printf("[c] FAILED %d check(s)\n", g_failures);
        return 1;
    }
    printf("[c] all checks passed\n");
    return 0;
}

// ---------------------------------------------------------------- view (opener)

static int view_read_channel(syn_handle ch, const syn_record_ref* rec, char* spark, float* rms, float* peak)
{
    syn_record_view view;
    int32_t st = syn_get_record(ch, rec, &view);
    double sum_squares = 0.0;
    double max_abs = 0.0;
    int i;

    if (st != SYN_OK) {
        check_status(st, SYN_OK, "get frame record");
        return 0;
    }
    if (view.length != CHANNEL_BYTES) {
        check(0, "channel bytes");
        return 0;
    }

    for (i = 0; i < SAMPLES_PER_CHANNEL; i++) {
        float value = r_f32(view.pointer + i * 4);
        double a = fabs((double)value);
        sum_squares += (double)value * (double)value;
        if (a > max_abs)
            max_abs = a;
    }

    build_spark(view.pointer, spark, 128);
    *rms = (float)sqrt(sum_squares / SAMPLES_PER_CHANNEL);
    *peak = (float)max_abs;
    return 1;
}

static void view_handle_frame(syn_handle ch, const uint8_t* payload, int32_t length, int* frames,
                              float* rms_a_out, float* rms_b_out, float* peak_a_out, float* peak_b_out)
{
    syn_record_ref a, b;
    char spark_a[128], spark_b[128];
    float rms_a = 0, peak_a = 0, rms_b = 0, peak_b = 0;
    int seq;
    uint8_t ack[4];

    if (length < FRAME_PAYLOAD_BYTES) {
        check(0, "frame payload length");
        return;
    }

    seq = r_i32(payload);
    memcpy(&a, payload + 4, RECORD_REF_BYTES);
    memcpy(&b, payload + 20, RECORD_REF_BYTES);
    check(seq == *frames, "frame sequence order");

    if (!view_read_channel(ch, &a, spark_a, &rms_a, &peak_a))
        return;
    if (!view_read_channel(ch, &b, spark_b, &rms_b, &peak_b))
        return;

    (*frames)++;
    *rms_a_out = rms_a;
    *rms_b_out = rms_b;
    *peak_a_out = peak_a;
    *peak_b_out = peak_b;
    printf("[c] frame %03d A %s B %s rmsA=%.2f rmsB=%.2f peakA=%.2f peakB=%.2f\n",
           *frames, spark_a, spark_b, rms_a, rms_b, peak_a, peak_b);

    w_i32(ack, seq);
    send_command(ch, OP_FRAME_CONSUMED, ack, 4);
}

static int view_send_measurement(syn_handle ch, int frames_seen,
                                 float rms_a, float rms_b, float peak_a, float peak_b,
                                 syn_record_ref* out_record)
{
    syn_record_ref rec;
    syn_record_view view;
    uint8_t ref_payload[RECORD_REF_BYTES];
    int32_t st = syn_rent(ch, MEASUREMENT_BYTES, &rec, &view);

    if (st != SYN_OK) {
        check_status(st, SYN_OK, "rent measurement record");
        return 0;
    }
    if (view.length != MEASUREMENT_BYTES) {
        check(0, "measurement view length");
        return 0;
    }

    w_i32(view.pointer, frames_seen);
    w_f32(view.pointer + 4, rms_a);
    w_f32(view.pointer + 8, rms_b);
    w_f32(view.pointer + 12, peak_a);
    w_f32(view.pointer + 16, peak_b);

    memcpy(ref_payload, &rec, RECORD_REF_BYTES);
    if (!send_command(ch, OP_MEASUREMENT_READY, ref_payload, RECORD_REF_BYTES))
        return 0;

    printf("[c] measurement record written: %u:%d len=%d\n",
           (unsigned)rec.region_index, rec.offset, rec.length);
    *out_record = rec;
    return 1;
}

static void view_handle_measurement_ack(syn_handle ch, const syn_record_ref* rec)
{
    syn_record_view view;
    int32_t owned = -1;
    uint64_t allocated = 0;

    printf("[c] source acknowledged measurement record\n");
    check(rec->generation != 0, "measurement record not empty");
    check_status(syn_release_record(ch, rec), SYN_OK, "release measurement record");
    check_status(syn_release_record(ch, rec), SYN_BAD_STATE, "release measurement record twice is BadState");
    check_status(syn_get_record(ch, rec, &view), SYN_BAD_STATE, "get released measurement is BadState");
    check_status(syn_compact(ch), SYN_OK, "compact after measurement");
    syn_get_owned_region_count(ch, &owned);
    syn_get_allocated_bytes(ch, &allocated);
    printf("[c] after compact: owned=%d allocated=%llu\n", owned, (unsigned long long)allocated);
    check(owned == 1, "persistent region survives compact");
}

static int view_session(syn_handle ch)
{
    uint32_t probe_batch = 0;
    int32_t st;
    int32_t owned = 0;
    DWORD start;
    int frames = 0;
    int measurement_sent = 0;
    int measurement_done = 0;
    int gain_sent = 0;
    int shutdown_sent = 0;
    int shutdown_acknowledged = 0;
    DWORD shutdown_deadline = 0;
    syn_record_ref measurement_record;
    float rms_a = 0, rms_b = 0, peak_a = 0, peak_b = 0;
    uint8_t buf[64];

    memset(&measurement_record, 0, sizeof(measurement_record));

    // Opener has no temp region and AutoGrow is false: batch rent returns NoPage.
    st = syn_begin_batch(ch, &probe_batch);
    check_status(st, SYN_OK, "begin batch");
    if (st == SYN_OK) {
        syn_record_ref rec;
        syn_record_view view;
        check_status(syn_rent_batch(ch, probe_batch, 64, &rec, &view), SYN_NO_PAGE, "opener batch rent is NoPage");
        check_status(syn_release_batch(ch, probe_batch), SYN_OK, "release empty batch");
        printf("[c] opener has no temp region and AutoGrow is false: batch rent -> NoPage (expected)\n");
    }

    check_status(syn_add_persistent_region(ch), SYN_OK, "add persistent region");
    syn_get_owned_region_count(ch, &owned);
    check(owned == 1, "opener owns one persistent region");

    start = GetTickCount();

    while (!shutdown_acknowledged) {
        DWORD now = GetTickCount();

        if (shutdown_sent && (int)(now - shutdown_deadline) >= 0) {
            printf("[c] shutdown reply timeout\n");
            return 5;
        }

        if (!shutdown_sent && (frames >= VIEW_FRAME_LIMIT || (int)(now - start) >= WAIT_MS)) {
            if (!send_command(ch, OP_SHUTDOWN, NULL, 0))
                return 5;
            shutdown_sent = 1;
            shutdown_deadline = now + REPLY_WAIT_MS;
            printf("[c] requested shutdown\n");
        }

        for (;;) {
            uint32_t opcode = 0;
            int32_t len = 0;
            st = syn_read_command(ch, buf, (int32_t)sizeof(buf), &opcode, &len);
            if (st == SYN_EMPTY)
                break;
            if (st != SYN_OK) {
                check_status(st, SYN_OK, "read command");
                break;
            }

            if (opcode == OP_FRAME_READY) {
                view_handle_frame(ch, buf, len, &frames, &rms_a, &rms_b, &peak_a, &peak_b);

                if (!measurement_sent && frames >= MEASUREMENT_FRAME) {
                    if (view_send_measurement(ch, frames, rms_a, rms_b, peak_a, peak_b, &measurement_record))
                        measurement_sent = 1;
                } else if (!gain_sent && frames >= GAIN_FRAME) {
                    uint8_t gain_payload[4];
                    w_i32(gain_payload, REQUESTED_GAIN);
                    if (!send_command(ch, OP_SET_GAIN, gain_payload, 4))
                        return 5;
                    gain_sent = 1;
                    printf("[c] requested gain %d%%\n", REQUESTED_GAIN);
                }
            } else if (opcode == OP_REPLY) {
                int64_t value = r_i64(buf);
                if (shutdown_sent) {
                    printf("[c] shutdown acknowledged (%lld)\n", (long long)value);
                    shutdown_acknowledged = 1;
                } else if (measurement_sent && !measurement_done) {
                    view_handle_measurement_ack(ch, &measurement_record);
                    measurement_done = 1;
                }
            } else {
                printf("[c] ignore unknown opcode=%u\n", (unsigned)opcode);
            }

            if (shutdown_acknowledged)
                break;
        }

        Sleep(1);
    }

    print_properties(ch, "final");
    printf("[c] session finished: %d frames\n", frames);
    return 0;
}

static int run_view(const char* name)
{
    syn_options opts;
    syn_handle ch = NULL;
    DWORD start;
    int32_t st;
    int rc;

    syn_default_options(&opts);
    opts.ring_bytes = RING_BYTES;
    opts.region_bytes = REGION_BYTES;

    start = GetTickCount();
    for (;;) {
        st = syn_open((const uint8_t*)name, &opts, &ch);
        if (st == SYN_OK)
            break;
        if (st != SYN_NOT_FOUND) {
            printf("[c] open failed -> %d\n", st);
            return 3;
        }
        if ((int)(GetTickCount() - start) >= WAIT_MS) {
            printf("[c] open timeout -> %d\n", st);
            return 3;
        }
        Sleep(100);
    }

    printf("[c] connected pid=%lu name=%s\n", (unsigned long)GetCurrentProcessId(), name);
    print_properties(ch, "initial");
    rc = view_session(ch);
    syn_destroy(ch);

    if (rc != 0)
        return rc;
    if (g_failures > 0) {
        printf("[c] FAILED %d check(s)\n", g_failures);
        return 1;
    }
    printf("[c] all checks passed\n");
    return 0;
}

int main(int argc, char** argv)
{
    const char* role = "source";
    const char* name = "synchrotron.signalscope.demo";
    int i;

    SetConsoleOutputCP(65001);

    for (i = 1; i < argc; i++) {
        if (strcmp(argv[i], "--role") == 0 && i + 1 < argc)
            role = argv[++i];
        else if (strcmp(argv[i], "--name") == 0 && i + 1 < argc)
            name = argv[++i];
    }

    if (strcmp(role, "source") == 0)
        return run_source(name);
    if (strcmp(role, "view") == 0)
        return run_view(name);

    printf("[c] unknown role: %s\n", role);
    return 2;
}
