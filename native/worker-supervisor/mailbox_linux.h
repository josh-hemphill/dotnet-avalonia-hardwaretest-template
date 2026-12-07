#ifndef HWT_MAILBOX_LINUX_H
#define HWT_MAILBOX_LINUX_H

#include "supervisor_mailbox.h"

/* Private mapping ownership only. Socket pairing/authenticated original-control
 * identity/SCM_RIGHTS ownership and original clock proof are separate mandatory
 * prerequisites. No mapping fact grants Start, Ready or provider authority. */
struct hwt_linux_mailbox;
struct hwt_linux_object_identity { uint64_t device, inode; };
struct hwt_linux_mailbox_facts {
    bool adoption_claimed, descriptors_taken, header_valid, final_seals_verified;
    bool verification_claimed, released;
    int setup_error, seal_error, close_error, unmap_error;
    unsigned unknown_resources;
};

struct hwt_linux_mailbox *hwt_linux_mailbox_prepare(void);
/* Transfers two distinct actually received FD slots, invalidating caller slots
 * before any later failure. Extents must already have GROW/SHRINK seals before
 * mapping, while FUTURE_WRITE must wait for the native writable phase view.
 * No wire integer may be used as a received FD.
 * Parent's immutable expected identities come from original control, never
 * from the offered objects. One controller owns this one-use receipt. */
int hwt_linux_mailbox_take(struct hwt_linux_mailbox *owner, int *deadline_fd, int *phase_fd,
    struct hwt_linux_object_identity expected_deadline, struct hwt_linux_object_identity expected_phase,
    const unsigned char startup_id[16], uint64_t frequency, int64_t startup_deadline);
/* A view is borrowed, not authority. All actual readers/CAS users must join
 * before close; no other thread mutates/snapshots this receipt concurrently.
 * Controller setup/cleanup are non-cancellable: disable pthread cancellation
 * for the whole owning role, use owned cooperative IO interrupts, and do not
 * re-enable cancellation during resource transfer or disposition publication. */
struct hwt_mailbox_view hwt_linux_mailbox_view(const struct hwt_linux_mailbox *owner);
struct hwt_linux_mailbox_facts hwt_linux_mailbox_snapshot(const struct hwt_linux_mailbox *owner);
/* One attempt only, AFTER Root's final-seal announcement and BEFORE ANY child
 * creation. Refusal cannot be retried into a new accepted startup budget. */
int hwt_linux_mailbox_verify_seals(struct hwt_linux_mailbox *owner);
/* After all actual users join. Invalidates slots before each release. Failed
 * release retains the exact obligation, never retries a possibly reused FD or
 * address, and prevents successful destruction. */
int hwt_linux_mailbox_close(struct hwt_linux_mailbox *owner);
int hwt_linux_mailbox_destroy(struct hwt_linux_mailbox *owner);

#endif
