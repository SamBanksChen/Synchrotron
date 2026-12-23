// 2026-12-23, 5.0, PurplePhoenixTGT, Deepseek
// Synchrotron C ABI demo (C side).
// Mirrors CInterop.CSharp so either side can be creator or opener:
//   CInterop.C --role creator --name synchrotron.cinterop.demo
//   CInterop.C --role opener  --name synchrotron.cinterop.demo

#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <windows.h>
#include "synchrotron.h"

#define OP_HELLO  1u
#define OP_WORK   3u
#define OP_DONE   5u

#define WAIT_MS 10000

static int g_failures = 0;

static void expect(int32_t actual, int32_t want, const char* what)
{
    if (actual != want) {
        printf("[c] FAIL %s: got %d want %d\n", what, actual, want);
        g_failures++;
    } else {
        printf("[c] ok   %s\n", what);
    }
}

static void fatal(const char* what, int32_t status)
{
    printf("[c] FATAL %s -> %d\n", what, status);
    exit(1);
}

static void fill_pattern(uint8_t* p, int32_t n, uint8_t seed)
{
    int32_t k;
    for (k = 0; k < n; k++)
        p[k] = (uint8_t)(seed + k * 7);
}

static int verify_pattern(const uint8_t* p, int32_t n, uint8_t seed)
{
    int32_t k;
    for (k = 0; k < n; k++)
        if (p[k] != (uint8_t)(seed + k * 7))
            return 0;
    return 1;
}

static int32_t connect_channel(const char* name, int is_creator, syn_handle* out)
{
    syn_options opts;
    syn_default_options(&opts);
    opts.auto_grow = is_creator ? 1 : 0;

    if (is_creator)
        return syn_create((const uint8_t*)name, &opts, out);

    DWORD start = GetTickCount();
    for (;;) {
        int32_t st = syn_open((const uint8_t*)name, &opts, out);
        if (st == SYN_OK)
            return SYN_OK;
        if (GetTickCount() - start >= WAIT_MS)
            return st;
        Sleep(10);
    }
}

static void wait_peer(syn_handle ch)
{
    DWORD start = GetTickCount();
    uint32_t pid = 0;
    while (GetTickCount() - start < WAIT_MS) {
        if (syn_get_opener_pid(ch, &pid) == SYN_OK && pid != 0) {
            printf("[c] peer claimed pid=%u\n", pid);
            return;
        }
        Sleep(5);
    }
    fatal("peer timeout", -1);
}

static int32_t read_next(syn_handle ch, uint8_t* buf, int32_t cap,
                         uint32_t* opcode, int32_t* len, DWORD deadline)
{
    for (;;) {
        int32_t st = syn_read_command(ch, buf, cap, opcode, len);
        if (st == SYN_OK)
            return SYN_OK;
        if (st != SYN_EMPTY)
            return st;
        if (GetTickCount() >= deadline)
            return SYN_EMPTY;
        Sleep(1);
    }
}

// Rent from batch temp region; opener has no AutoGrow, so fall back to a persistent region.
static int32_t rent_record(syn_handle ch, uint32_t batch_id, int32_t bytes,
                           syn_record_ref* rec, syn_record_view* view, int* used_batch)
{
    int32_t st;
    if (batch_id != 0) {
        st = syn_rent_batch(ch, batch_id, bytes, rec, view);
        if (st == SYN_OK) {
            *used_batch = 1;
            return SYN_OK;
        }
        if (st != SYN_NO_PAGE && st != SYN_FULL)
            return st;
    }
    st = syn_add_persistent_region(ch);
    if (st != SYN_OK)
        return st;
    *used_batch = 0;
    return syn_rent(ch, bytes, rec, view);
}

static void print_properties(syn_handle ch, const char* tag)
{
    int32_t role = -1, alive = -1, mapped = -1, ring = -1, owned = -1, wfree = -1, wpending = -1, rpending = -1, maxpayload = -1;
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
    syn_get_write_free_bytes(ch, &wfree);
    syn_get_write_pending_bytes(ch, &wpending);
    syn_get_read_pending_bytes(ch, &rpending);
    syn_get_max_payload_bytes(ch, &maxpayload);
    syn_get_options(ch, &opts);

    printf("[c] %s role=%d alive=%d mapped=%d ring=%d openerPid=%u\n", tag, role, alive, mapped, ring, pid);
    printf("[c] %s maxTotal=%llu allocated=%llu owned=%d\n", tag,
           (unsigned long long)max_total, (unsigned long long)allocated, owned);
    printf("[c] %s writeFree=%d writePending=%d readPending=%d maxPayload=%d\n", tag,
           wfree, wpending, rpending, maxpayload);
    printf("[c] %s opts ring=%d region=%d mainData=%d autoGrow=%d\n", tag,
           opts.ring_bytes, opts.region_bytes, opts.main_data_bytes, opts.auto_grow);
}

int main(int argc, char** argv)
{
    const char* role = "creator";
    const char* name = "synchrotron.cinterop.demo";
    int i;

    for (i = 1; i < argc; i++) {
        if (strcmp(argv[i], "--role") == 0 && i + 1 < argc)
            role = argv[++i];
        else if (strcmp(argv[i], "--name") == 0 && i + 1 < argc)
            name = argv[++i];
    }

    int is_creator = (strcmp(role, "creator") == 0);
    syn_handle ch = NULL;

    int32_t st = connect_channel(name, is_creator, &ch);
    if (st != SYN_OK)
        fatal("connect", st);
    printf("[c] connected role=%s name=%s\n", role, name);

    if (is_creator)
        wait_peer(ch);

    print_properties(ch, "initial");

    // ---- options helpers
    syn_options def;
    expect(syn_default_options(&def), SYN_OK, "default_options");
    expect(def.ring_bytes, SYN_DEFAULT_RING_BYTES, "default ring_bytes");
    expect(def.region_bytes, SYN_DEFAULT_REGION_BYTES, "default region_bytes");
    expect(syn_options_is_valid(&def), 1, "options_is_valid(default)");

    syn_options odd;
    syn_default_options(&odd);
    odd.ring_bytes = 10000;
    syn_options normalized;
    expect(syn_normalize_options(&odd, &normalized), SYN_OK, "normalize_options");
    expect(normalized.ring_bytes, 10048, "normalize ring up to 64");

    syn_record_ref empty_ref;
    memset(&empty_ref, 0, sizeof(empty_ref));
    expect(syn_record_ref_is_empty(&empty_ref), 1, "empty ref is empty");
    expect(syn_batch_is_empty(0), 1, "batch 0 is empty");

    // ---- ring: each side writes to its own write ring; the peer reads them.
    // Creator uses opcodes 100..102, opener uses 200..202, so each side can tell
    // the peer's messages apart from its own.
    uint8_t out[64];
    uint8_t in[64];
    uint32_t opcode = 0;
    int32_t len = 0;
    int32_t k;
    uint32_t my_base = is_creator ? 100u : 200u;
    uint32_t peer_base = is_creator ? 200u : 100u;

    for (k = 0; k < 3; k++) {
        out[0] = (uint8_t)k;
        expect(syn_write_command(ch, my_base + (uint32_t)k, out, 1), SYN_OK, "write_command");
    }

    DWORD ring_deadline = GetTickCount() + WAIT_MS;
    for (k = 0; k < 3; k++) {
        if (k == 0) {
            // Peek must not advance the read pointer.
            DWORD pstart = GetTickCount();
            for (;;) {
                st = syn_peek_command(ch, &opcode, &len);
                if (st == SYN_OK || GetTickCount() - pstart >= WAIT_MS)
                    break;
                if (st != SYN_EMPTY)
                    break;
                Sleep(1);
            }
            expect(st, SYN_OK, "peek_command");
            expect((int32_t)opcode, (int32_t)peer_base, "peek sees peer first opcode");
            expect(len, 1, "peek sees peer first length");
        }

        st = read_next(ch, in, (int32_t)sizeof(in), &opcode, &len, ring_deadline);
        expect(st, SYN_OK, "read_command");
        expect((int32_t)opcode, (int32_t)(peer_base + (uint32_t)k), "read peer opcode order");
        expect(len, 1, "read payload length");
        expect((int32_t)in[0], k, "read payload value");
    }

    // ---- bad arguments
    expect(syn_write_command(ch, SYN_SKIP_OPCODE, out, 0), SYN_INVALID_ARGUMENT, "skip opcode rejected");
    {
        syn_handle bad = NULL;
        int32_t dummy_role = 0;
        expect(syn_create((const uint8_t*)"", NULL, &bad), SYN_INVALID_ARGUMENT, "empty name rejected");
        expect(syn_get_role((syn_handle)NULL, &dummy_role), SYN_INVALID_ARGUMENT, "null handle rejected");
    }

    // ---- hello exchange
    {
        char msg[64];
        int n = snprintf(msg, sizeof(msg), "hello from C/%s", role);
        expect(syn_write_command(ch, OP_HELLO, (const uint8_t*)msg, (int32_t)(n + 1)), SYN_OK, "write hello");

        DWORD deadline = GetTickCount() + WAIT_MS;
        int got_hello = 0;
        while (!got_hello) {
            st = read_next(ch, in, (int32_t)sizeof(in), &opcode, &len, deadline);
            if (st != SYN_OK)
                fatal("wait hello", st);
            if (opcode == OP_HELLO && len > 0) {
                in[len < (int32_t)sizeof(in) ? len : (int32_t)sizeof(in) - 1] = 0;
                printf("[c] peer hello: %s\n", (const char*)in);
                got_hello = 1;
            }
        }
    }

    // ---- record exchange: rent -> fill -> send ref -> peer reads -> done
    {
        const int32_t RECORD_BYTES = 4096;
        const uint8_t SEED = (uint8_t)(is_creator ? 0x11 : 0x22);

        uint32_t batch_id = 0;
        st = syn_begin_batch(ch, &batch_id);
        expect(st, SYN_OK, "begin_batch");

        syn_record_ref rec;
        syn_record_view view;
        int used_batch = 0;
        st = rent_record(ch, batch_id, RECORD_BYTES, &rec, &view, &used_batch);
        if (st != SYN_OK)
            fatal("rent", st);
        printf("[c] rented region=%u offset=%d length=%d gen=%u batch=%d\n",
               rec.region_index, rec.offset, rec.length, rec.generation, used_batch);
        expect((int32_t)rec.length, RECORD_BYTES, "record length");
        expect((int32_t)(view.length), RECORD_BYTES, "view length");
        expect(view.pointer == (uint8_t*)0 ? 0 : 1, 1, "view pointer non-null");

        fill_pattern(view.pointer, RECORD_BYTES, SEED);

        uint8_t ref_payload[16];
        memcpy(ref_payload, &rec, 16);
        expect(syn_write_command(ch, OP_WORK, ref_payload, 16), SYN_OK, "write work ref");

        DWORD deadline = GetTickCount() + WAIT_MS;
        int got_peer_work = 0;
        int got_done = 0;
        while (!got_peer_work || !got_done) {
            st = read_next(ch, in, (int32_t)sizeof(in), &opcode, &len, deadline);
            if (st != SYN_OK)
                fatal("wait peer work", st);

            if (opcode == OP_WORK && len == 16) {
                syn_record_ref peer_ref;
                syn_record_view peer_view;
                memcpy(&peer_ref, in, 16);
                st = syn_get_record(ch, &peer_ref, &peer_view);
                if (st != SYN_OK)
                    fatal("get_record", st);
                printf("[c] read peer record region=%u offset=%d length=%d gen=%u\n",
                       peer_ref.region_index, peer_ref.offset, peer_ref.length, peer_ref.generation);
                expect(verify_pattern(peer_view.pointer, peer_view.length, is_creator ? 0x22 : 0x11),
                       1, "peer record content matches");
                got_peer_work = 1;
                expect(syn_write_command(ch, OP_DONE, NULL, 0), SYN_OK, "write done");
            } else if (opcode == OP_DONE) {
                got_done = 1;
            }
        }

        if (used_batch) {
            st = syn_release_batch(ch, batch_id);
            expect(st, SYN_OK, "release_batch");
            expect(syn_release_batch(ch, batch_id), SYN_OK, "release_batch idempotent");
        } else {
            st = syn_release_record(ch, &rec);
            expect(st, SYN_OK, "release_record");
        }
    }

    // ---- persistent region: manual rent and release
    {
        expect(syn_add_persistent_region(ch), SYN_OK, "add_persistent_region");

        syn_record_ref rec;
        syn_record_view view;
        st = syn_rent(ch, 1024, &rec, &view);
        if (st != SYN_OK)
            fatal("rent persistent", st);
        fill_pattern(view.pointer, view.length, 0x33);
        expect(verify_pattern(view.pointer, view.length, 0x33), 1, "persistent content");
        expect(syn_release_record(ch, &rec), SYN_OK, "release persistent record");
        expect(syn_release_record(ch, &rec), SYN_BAD_STATE, "release twice is BadState");
        expect(syn_get_record(ch, &rec, &view), SYN_BAD_STATE, "get after release is BadState");
    }

    // ---- compact
    expect(syn_compact(ch), SYN_OK, "compact");

    // Let the peer drain its read ring so the final snapshot is stable.
    {
        DWORD settle = GetTickCount() + 500;
        while (GetTickCount() < settle) {
            int32_t wp = 0, rp = 0;
            syn_get_write_pending_bytes(ch, &wp);
            syn_get_read_pending_bytes(ch, &rp);
            if (wp == 0 && rp == 0)
                break;
            Sleep(2);
        }
    }

    print_properties(ch, "final");

    syn_destroy(ch);
    printf("[c] destroyed\n");

    if (g_failures > 0) {
        printf("[c] FAILED %d check(s)\n", g_failures);
        return 1;
    }
    printf("[c] all checks passed\n");
    return 0;
}
