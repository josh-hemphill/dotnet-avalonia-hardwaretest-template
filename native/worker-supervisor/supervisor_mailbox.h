#ifndef HWT_SUPERVISOR_MAILBOX_H
#define HWT_SUPERVISOR_MAILBOX_H

#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>

/* Private x64 little-endian shared-memory ABI, not an instrument protocol.
 * Mappings, exact object identity/access, seal/bootstrap proof and all users'
 * ownership must already be retained by the caller. A pointer is NOT proof. */
#define HWT_MAILBOX_BYTES 4096
#define HWT_MAILBOX_VERSION 1
#define HWT_NO_RETIREMENT INT64_MAX

struct hwt_mailbox_header {
    unsigned char magic[8];
    uint32_t version, bytes;
    unsigned char startup_id[16];
    uint64_t clock_frequency;
};
struct hwt_deadline_page {
    struct hwt_mailbox_header header;
    int64_t startup_deadline;
    unsigned char reserved0[16];
    _Alignas(64) int64_t earliest_retirement;
    uint64_t ordinary_cut;
    unsigned char reserved1[HWT_MAILBOX_BYTES - 80];
};
struct hwt_phase_page {
    struct hwt_mailbox_header header;
    unsigned char reserved0[24];
    _Alignas(64) uint64_t phase;
    unsigned char reserved1[HWT_MAILBOX_BYTES - 72];
};

enum hwt_startup_phase {
    HWT_PHASE_INVALID = -1,
    HWT_PHASE_PENDING = 0, HWT_PHASE_READY = 1,
    HWT_PHASE_ROOT_TIMEOUT = 2, HWT_PHASE_NATIVE_STARTUP_EXPIRED = 3,
    HWT_PHASE_ROOT_CANCELLED = 4, HWT_PHASE_ROOT_ORDINARY_CUT = 5,
    HWT_PHASE_NATIVE_EXACT_EXIT = 6, HWT_PHASE_NATIVE_SETUP_FAILURE = 7,
    HWT_PHASE_NATIVE_TRANSPORT_LOSS = 8, HWT_PHASE_NATIVE_CONTROL_LOSS = 9,
    HWT_PHASE_ROOT_OWNERSHIP_UNKNOWN = 10
};
enum hwt_phase_actor { HWT_PHASE_ACTOR_ROOT, HWT_PHASE_ACTOR_NATIVE };
struct hwt_mailbox_view {
    const struct hwt_deadline_page *deadline;
    struct hwt_phase_page *phase;
};
struct hwt_mailbox_snapshot {
    enum hwt_startup_phase phase;
    int64_t earliest_retirement;
    bool ordinary_cut, valid;
};
struct hwt_phase_commit { enum hwt_startup_phase phase; bool won; };

/* Construction exists for native fixtures and the shared ABI oracle only.
 * Root production preparation must independently create/protect/map the exact
 * capability objects before acceptance. No initializer may touch a live page. */
bool hwt_mailbox_initialize(struct hwt_deadline_page *deadline, struct hwt_phase_page *phase,
    const unsigned char startup_id[16], uint64_t clock_frequency, int64_t startup_deadline);
bool hwt_mailbox_validate(struct hwt_mailbox_view view, const unsigned char expected_id[16],
    uint64_t expected_frequency, int64_t expected_startup_deadline);
struct hwt_mailbox_snapshot hwt_mailbox_read(struct hwt_mailbox_view view);
/* Returns the atomic cause AND whether this exact invocation won its CAS.
 * Observing a prior identical cause never grants a second commitment.
 * INVALID reports illegal actor/cause/data. Native expiry is deliberately
 * refused here: only the checked expiry entry point may attempt that cause.
 * Only Pending can change. Winning Ready precedes future loss; it does not
 * promise continued life. Native exit/setup callers commit BEFORE event write. */
struct hwt_phase_commit hwt_mailbox_commit(struct hwt_mailbox_view view,
    enum hwt_phase_actor actor, enum hwt_startup_phase proposed);
/* Fixed Root-only stores for its accepted retirement role. Serialized by Root's
 * gate. A later deadline never extends the earlier value. No syscall/callback.
 * No ordinary cut closes raw stdin; committed sends/Abort still own transport. */
bool hwt_mailbox_root_retire(struct hwt_deadline_page *deadline, int64_t earlier_deadline, bool cut);
/* Startup watchdog may attempt expiry only after its fresh original deadline
 * sample. Returns current winner; Ready winning first never gains startup kill.
 * Independent Root retirement remains authoritative after Ready. */
struct hwt_phase_commit hwt_mailbox_expire(struct hwt_mailbox_view view, int64_t fresh_now);

#endif
