#ifndef HWT_ROOT_MAILBOX_LINUX_H
#define HWT_ROOT_MAILBOX_LINUX_H

#include "mailbox_linux.h"

struct hwt_linux_root_mailbox;
struct hwt_linux_root_mailbox_facts {
    bool creation_claimed, ready, offer_claimed, finalization_claimed, final_seals_verified, released;
    int setup_error, deadline_seal_error, phase_seal_error, close_error, unmap_error;
    unsigned unknown_resources;
};
struct hwt_linux_mailbox_offer {
    int deadline_read_only, phase_read_write;
    struct hwt_linux_object_identity deadline_identity, phase_identity;
};

/* Root-owned, private Linux mailbox storage. One owning role, no concurrent
 * access to the owner record, and no pthread cancellation during ownership
 * operations. Create before accepting supervisor launch. No socket, clock or
 * control-ACK checks are performed by this storage layer. */
struct hwt_linux_root_mailbox *hwt_linux_root_mailbox_prepare(void);
int hwt_linux_root_mailbox_create(struct hwt_linux_root_mailbox *owner,
    const unsigned char startup_id[16], uint64_t frequency, int64_t startup_deadline);
struct hwt_linux_root_mailbox_facts hwt_linux_root_mailbox_snapshot(
    const struct hwt_linux_root_mailbox *owner);

/* Borrow exact local views. The caller owns the Root publication gate and must
 * join all local and remote users before releasing the actual objects. */
struct hwt_mailbox_view hwt_linux_root_mailbox_view(const struct hwt_linux_root_mailbox *owner);
struct hwt_deadline_page *hwt_linux_root_mailbox_deadline(const struct hwt_linux_root_mailbox *owner);

/* Call once after committing the actual paired R15 offer. Returned FDs are
 * borrowed for that single send attempt. Do not close, duplicate locally, or
 * reuse the offered slots; join the actual send before closing the owner. */
int hwt_linux_root_mailbox_offer(struct hwt_linux_root_mailbox *owner,
    struct hwt_linux_mailbox_offer *offer);
/* Call once after the original supervisor control stream acknowledges both
 * exact views. The coordinator independently enforces that ACK and the
 * supervisor's final-seal ACK before allowing Start. */
int hwt_linux_root_mailbox_finalize(struct hwt_linux_root_mailbox *owner);

/* One release attempt per acquired resource. Failure preserves the exact
 * unresolved obligation and does not prevent attempting sibling releases. */
int hwt_linux_root_mailbox_close(struct hwt_linux_root_mailbox *owner);
int hwt_linux_root_mailbox_destroy(struct hwt_linux_root_mailbox *owner);

#endif
