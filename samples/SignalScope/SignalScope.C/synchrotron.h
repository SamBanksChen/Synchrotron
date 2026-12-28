// 2026-12-23, 5.0, PurplePhoenixTGT, Deepseek
// C ABI header for Synchrotron (Windows x64, little-endian).
// API and layout contract: docs/Api/API_CABI.md. Quick start: docs/Guide/QUICKSTART_C.md.
// RecordRef and RecordView are the managed types themselves (blittable, sequential),
// so no wrapper conversion is performed at the boundary.

#ifndef SYNCHROTRON_H
#define SYNCHROTRON_H

#include <stdint.h>
#include <stddef.h>

#if defined(_WIN32)
#  if defined(SYNCHROTRON_BUILD)
#    define SYN_API __declspec(dllexport)
#  else
#    define SYN_API __declspec(dllimport)
#  endif
#else
#  define SYN_API
#endif

#ifdef __cplusplus
extern "C" {
#endif

// ---------------------------------------------------------------- constants

#define SYN_MAGIC                0x434E5953u  /* ASCII "SYNC" little-endian */
#define SYN_VERSION_MAJOR        1
#define SYN_VERSION_MINOR        0
#define SYN_HEADER_BYTES         512
#define SYN_BLOCK_HEADER_BYTES   8
#define SYN_BLOCK_ALIGNMENT      16
#define SYN_RING_CONTROL_BYTES   128
#define SYN_FRAME_HEADER_BYTES   8
#define SYN_FRAME_ALIGNMENT      8
#define SYN_SKIP_OPCODE          0xFFFFFFFEu  /* reserved; do not use */
#define SYN_OPTION_ALIGNMENT     64
#define SYN_ABI_VERSION          1            /* exported C ABI surface version */
#define SYN_ABI_ENDIAN_LITTLE    1            /* value reported by syn_abi_info.endianness */

#define SYN_DEFAULT_RING_BYTES   16384
#define SYN_DEFAULT_REGION_BYTES 262144

// ---------------------------------------------------------------- status codes

typedef enum syn_status {
    SYN_OK               = 0,
    SYN_EMPTY            = 1,
    SYN_FULL             = 2,
    SYN_BAD_MAGIC        = 3,
    SYN_BAD_VERSION      = 4,
    SYN_PAYLOAD_TOO_LARGE = 5,
    SYN_INVALID_ARGUMENT = 6,
    SYN_NO_PAGE          = 7,
    SYN_BAD_STATE        = 8,
    SYN_NOT_FOUND        = 9,
    SYN_NO_REGION        = 10
} syn_status;

// ---------------------------------------------------------------- role

typedef enum syn_role {
    SYN_ROLE_CREATOR = 0,
    SYN_ROLE_OPENER  = 1
} syn_role;

// ---------------------------------------------------------------- handle

/* Opaque channel handle. Never dereference; pass back unchanged. */
typedef void* syn_handle;

// ---------------------------------------------------------------- structures

/* Mirrors ChannelOptions. Field order is the ABI layout.
 * AutoGrow is 0/1 because C _Bool is 1 byte while the boundary uses 32-bit integers. */
typedef struct syn_options {
    int32_t  ring_bytes;
    int32_t  region_bytes;
    int32_t  main_data_bytes;
    int32_t  auto_grow;      /* 0 = false, 1 = true */
    uint64_t max_total_bytes;
} syn_options;

/* Mirrors RecordRef: region_index(4) + offset(4) + length(4) + generation(4) = 16 bytes.
 * The same 16 bytes are the serialized form placed in a command payload. */
typedef struct syn_record_ref {
    uint32_t region_index;
    int32_t  offset;
    int32_t  length;
    uint32_t generation;
} syn_record_ref;

/* Mirrors RecordView: pointer(8)@0 + record(16)@8 + length(4)@24, 32 bytes total.
 * The trailing 4 bytes are padding; do not read them. */
typedef struct syn_record_view {
    uint8_t*       pointer;   /* payload start, points into shared memory */
    syn_record_ref record;
    int32_t        length;
    int32_t        _reserved;
} syn_record_view;

/* Filled by syn_get_abi_info. Field order is the ABI layout.
 * A binding compares these values with its own declaration to catch layout mismatch early. */
typedef struct syn_abi_info {
    uint32_t struct_size;       /* sizeof(syn_abi_info), 32 */
    uint32_t abi_version;       /* SYN_ABI_VERSION */
    uint32_t options_size;      /* sizeof(syn_options), 24 */
    uint32_t record_ref_size;   /* sizeof(syn_record_ref), 16 */
    uint32_t record_view_size;  /* sizeof(syn_record_view), 32 */
    uint32_t pointer_size;      /* sizeof(void*), 8 on x64 */
    uint32_t endianness;        /* SYN_ABI_ENDIAN_LITTLE */
    uint32_t _reserved;         /* always 0 */
} syn_abi_info;

#if defined(__STDC_VERSION__) && __STDC_VERSION__ >= 201112L
_Static_assert(sizeof(syn_options) == 24, "syn_options must be 24 bytes");
_Static_assert(offsetof(syn_options, auto_grow) == 12, "auto_grow offset");
_Static_assert(offsetof(syn_options, max_total_bytes) == 16, "max_total_bytes offset");
_Static_assert(sizeof(syn_record_ref) == 16, "syn_record_ref must be 16 bytes");
_Static_assert(offsetof(syn_record_ref, offset) == 4, "offset offset");
_Static_assert(offsetof(syn_record_ref, length) == 8, "length offset");
_Static_assert(offsetof(syn_record_ref, generation) == 12, "generation offset");
_Static_assert(sizeof(syn_record_view) == 32, "syn_record_view must be 32 bytes");
_Static_assert(offsetof(syn_record_view, record) == 8, "record offset");
_Static_assert(offsetof(syn_record_view, length) == 24, "length offset");
_Static_assert(sizeof(syn_abi_info) == 32, "syn_abi_info must be 32 bytes");
_Static_assert(offsetof(syn_abi_info, abi_version) == 4, "abi_version offset");
_Static_assert(offsetof(syn_abi_info, endianness) == 24, "endianness offset");
#endif

// ---------------------------------------------------------------- abi self-check

/* Fill *out with ABI self-check values. Returns SYN_OK; out NULL returns SYN_INVALID_ARGUMENT. */
SYN_API int32_t syn_get_abi_info(syn_abi_info* out);

// ---------------------------------------------------------------- options

/* Fill *out with default option values (same defaults as ChannelOptions). */
SYN_API int32_t syn_default_options(syn_options* out);

/* Returns 1 when the option values are within range, 0 otherwise. */
SYN_API int32_t syn_options_is_valid(const syn_options* options);

/* Normalize: align byte counts up to 64. Returns SynStatus value. */
SYN_API int32_t syn_normalize_options(const syn_options* input, syn_options* output);

// ---------------------------------------------------------------- lifecycle

/* Create a named segment. Name is UTF-8, NUL-terminated. options may be NULL. */
SYN_API int32_t syn_create(const uint8_t* name, const syn_options* options, syn_handle* out_handle);

/* Open an existing segment and claim the peer slot. options may be NULL. */
SYN_API int32_t syn_open(const uint8_t* name, const syn_options* expected_options, syn_handle* out_handle);

/* Release all local mappings and the handle. Safe on NULL. */
SYN_API void syn_destroy(syn_handle handle);

// ---------------------------------------------------------------- helpers

/* Returns 1 when the reference is empty (generation == 0). */
SYN_API int32_t syn_record_ref_is_empty(const syn_record_ref* record);

/* Returns 1 when the batch id is 0 (invalid). */
SYN_API int32_t syn_batch_is_empty(uint32_t batch_id);

// ---------------------------------------------------------------- properties

SYN_API int32_t syn_get_role(syn_handle handle, int32_t* out_role);
SYN_API int32_t syn_get_options(syn_handle handle, syn_options* out_options);
SYN_API int32_t syn_get_alive(syn_handle handle, int32_t* out_alive);
SYN_API int32_t syn_get_mapped_region_count(syn_handle handle, int32_t* out_count);
SYN_API int32_t syn_get_ring_bytes(syn_handle handle, int32_t* out_ring_bytes);
SYN_API int32_t syn_get_opener_pid(syn_handle handle, uint32_t* out_pid);
SYN_API int32_t syn_get_max_total_bytes(syn_handle handle, uint64_t* out_bytes);
SYN_API int32_t syn_get_allocated_bytes(syn_handle handle, uint64_t* out_bytes);
SYN_API int32_t syn_get_owned_region_count(syn_handle handle, int32_t* out_count);
SYN_API int32_t syn_get_write_free_bytes(syn_handle handle, int32_t* out_bytes);
SYN_API int32_t syn_get_write_pending_bytes(syn_handle handle, int32_t* out_bytes);
SYN_API int32_t syn_get_read_pending_bytes(syn_handle handle, int32_t* out_bytes);
SYN_API int32_t syn_get_max_payload_bytes(syn_handle handle, int32_t* out_bytes);

// ---------------------------------------------------------------- command ring

/* Write one frame. payload may be NULL when payload_length is 0. */
SYN_API int32_t syn_write_command(syn_handle handle, uint32_t opcode, const uint8_t* payload, int32_t payload_length);

/* Peek the next command without advancing the read pointer. */
SYN_API int32_t syn_peek_command(syn_handle handle, uint32_t* out_opcode, int32_t* out_payload_length);

/* Read the next command into the caller buffer and advance the read pointer.
 * Returns SYN_PAYLOAD_TOO_LARGE (read pointer unchanged) when the buffer is too small. */
SYN_API int32_t syn_read_command(syn_handle handle, uint8_t* destination, int32_t destination_length,
                                 uint32_t* out_opcode, int32_t* out_payload_length);

// ---------------------------------------------------------------- batches and records

SYN_API int32_t syn_begin_batch(syn_handle handle, uint32_t* out_batch_id);
SYN_API int32_t syn_rent_batch(syn_handle handle, uint32_t batch_id, int32_t payload_bytes,
                               syn_record_ref* out_record, syn_record_view* out_view);
SYN_API int32_t syn_release_batch(syn_handle handle, uint32_t batch_id);

SYN_API int32_t syn_rent(syn_handle handle, int32_t payload_bytes,
                         syn_record_ref* out_record, syn_record_view* out_view);
SYN_API int32_t syn_get_record(syn_handle handle, const syn_record_ref* record, syn_record_view* out_view);

/* Copy the record payload into the caller buffer. The record stays owned by its renter;
 * no release is implied. When destination_length is too small returns SYN_PAYLOAD_TOO_LARGE
 * and sets *out_length to the required size (read pointer and ownership are unchanged). */
SYN_API int32_t syn_get_record_copy(syn_handle handle, const syn_record_ref* record,
                                    uint8_t* destination, int32_t destination_length,
                                    int32_t* out_length);

SYN_API int32_t syn_release_record(syn_handle handle, const syn_record_ref* record);

// ---------------------------------------------------------------- regions and compaction

SYN_API int32_t syn_add_persistent_region(syn_handle handle);
SYN_API int32_t syn_compact(syn_handle handle);

#ifdef __cplusplus
}
#endif

#endif /* SYNCHROTRON_H */
