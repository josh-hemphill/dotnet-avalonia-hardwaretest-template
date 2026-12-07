#ifndef HWT_RIGHTS_LINUX_H
#define HWT_RIGHTS_LINUX_H

#include "mailbox_linux.h"

#define HWT_RIGHTS_OFFER_BYTES 32
struct hwt_linux_rights;
struct hwt_linux_rights_facts {
    bool receive_claimed, received, accepted, move_claimed, moved, closed, released;
    bool ancillary_unknown, pidfd_option_supported;
    unsigned received_descriptors, owned_descriptors, unknown_descriptors, message_flags;
    unsigned pidfd_records;
    int receive_error, move_error, close_error, pidfd_error_value;
    int64_t payload_bytes;
};

/* Private disconnected ownership, NOT authenticated capability admission.
 * R15 original-control reversed endpoint ACK must precede production sends.
 * Prepare before receive. Sole controller disables pthread cancellation for its
 * entire role, holds the original socket's exclusive receive/options lease,
 * and retains private valid writable syscall output pages through return.
 * No concurrent recv/peek, descriptor replacement, inspection or cleanup.
 * One startup/phase may not be rearmed using a fresh receipt after refusal. */
struct hwt_linux_rights *hwt_linux_rights_prepare(void);
/* Borrows a pinned connected Unix seqpacket socket. One nonblocking attempt;
 * EAGAIN/EINTR/EOF are terminal. Expected bytes are original-control consistency
 * data, not authentication/clock/object proof. Socket ownership and queued
 * capability disposition remain the caller's obligation after any refusal. */
int hwt_linux_rights_receive(struct hwt_linux_rights *owner, int socket_fd,
    const unsigned char expected_offer[HWT_RIGHTS_OFFER_BYTES]);
/* Destination must already be prepared. Moves actual received slots, never
 * payload integers. Once destination takes them it alone owns its failed or
 * successful mappings/descriptors. No retry after any move attempt. */
int hwt_linux_rights_move_mailbox(struct hwt_linux_rights *owner, struct hwt_linux_mailbox *destination,
    struct hwt_linux_object_identity expected_deadline, struct hwt_linux_object_identity expected_phase,
    const unsigned char startup_id[16], uint64_t frequency, int64_t startup_deadline);
struct hwt_linux_rights_facts hwt_linux_rights_snapshot(const struct hwt_linux_rights *owner);
/* Terminal; invalidates each slot before one close attempt. Unknown close or
 * ancillary ownership is retained, never retried, and prevents destruction. */
int hwt_linux_rights_close(struct hwt_linux_rights *owner);
int hwt_linux_rights_destroy(struct hwt_linux_rights *owner);

#endif
