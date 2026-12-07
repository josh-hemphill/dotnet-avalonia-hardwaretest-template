#define _GNU_SOURCE
#include "rights_linux.h"
#if !defined(__linux__) || !defined(__x86_64__)
#error This receipt requires Linux x64.
#endif
#include <errno.h>
#include <stdlib.h>
#include <string.h>
#include <sys/socket.h>
#include <sys/un.h>
#include <unistd.h>

/* Stable Linux socket ABI, including builds with pre-6.5 userspace headers.
 * ENOPROTOOPT alone means the running kernel cannot auto-deliver PIDFDs. */
#ifdef SO_PASSPIDFD
_Static_assert(SO_PASSPIDFD == 76, "Unexpected Linux SO_PASSPIDFD ABI");
#endif
#ifdef SCM_PIDFD
_Static_assert(SCM_PIDFD == 4, "Unexpected Linux SCM_PIDFD ABI");
#endif
#define HWT_SO_PASSPIDFD 76
#define HWT_SCM_PIDFD 4
#define HWT_MAX_RIGHTS 253
#define HWT_RECEIVED_SLOTS (HWT_MAX_RIGHTS + 1)
#define HWT_CONTROL_BYTES (CMSG_SPACE(HWT_MAX_RIGHTS * sizeof(int)) + CMSG_SPACE(sizeof(struct ucred)) + CMSG_SPACE(sizeof(int)))

struct hwt_linux_rights {
    struct hwt_linux_rights_facts facts;
    int descriptors[HWT_RECEIVED_SLOTS];
    struct { int descriptor, error; } unknown[HWT_RECEIVED_SLOTS];
    unsigned char payload[HWT_RIGHTS_OFFER_BYTES];
    _Alignas(struct cmsghdr) unsigned char control[HWT_CONTROL_BYTES];
};

struct hwt_linux_rights *hwt_linux_rights_prepare(void)
{
    struct hwt_linux_rights *owner = calloc(1, sizeof(*owner));
    if (owner != NULL)
        for (unsigned i = 0; i < HWT_RECEIVED_SLOTS; ++i) owner->descriptors[i] = -1;
    return owner;
}
struct hwt_linux_rights_facts hwt_linux_rights_snapshot(const struct hwt_linux_rights *owner)
{
    struct hwt_linux_rights_facts facts = owner->facts;
    for (unsigned i = 0; i < HWT_RECEIVED_SLOTS; ++i)
        if (owner->descriptors[i] >= 0) ++facts.owned_descriptors;
    return facts;
}
static int option(int descriptor, int name, int *value)
{
    socklen_t bytes = sizeof(*value);
    if (getsockopt(descriptor, SOL_SOCKET, name, value, &bytes) != 0) return errno;
    return bytes == sizeof(*value) ? 0 : EPROTO;
}
static int socket_valid(struct hwt_linux_rights *owner, int descriptor)
{
    const int names[] = { SO_DOMAIN, SO_TYPE, SO_PROTOCOL };
    const int expected[] = { AF_UNIX, SOCK_SEQPACKET, 0 };
    for (unsigned i = 0; i < sizeof(names) / sizeof(names[0]); ++i) {
        int value = -1, failure = option(descriptor, names[i], &value);
        if (failure != 0) return failure;
        if (value != expected[i]) return EPROTOTYPE;
    }
    int enabled = -1, failure = option(descriptor, HWT_SO_PASSPIDFD, &enabled);
    if (failure != 0 && failure != ENOPROTOOPT) return failure;
    owner->facts.pidfd_option_supported = failure == 0;
    if (failure == 0 && enabled != 0) return EACCES;
    struct sockaddr_un peer;
    socklen_t length = sizeof(peer);
    if (getpeername(descriptor, (struct sockaddr *)&peer, &length) != 0) return errno;
    return length >= sizeof(peer.sun_family) && length <= sizeof(peer) && peer.sun_family == AF_UNIX ? 0 : EPROTO;
}
static void own_descriptor(struct hwt_linux_rights *owner, int descriptor)
{
    if (descriptor < 0) { owner->facts.ancillary_unknown = true; return; }
    /* Kernel-delivered descriptors are unique. Defensive deduplication avoids
     * a second close if a malformed returned span ever violates that premise. */
    for (unsigned i = 0; i < owner->facts.received_descriptors; ++i)
        if (owner->descriptors[i] == descriptor) { owner->facts.ancillary_unknown = true; return; }
    if (owner->facts.received_descriptors == HWT_RECEIVED_SLOTS) {
        owner->facts.ancillary_unknown = true;
        return; /* Impossible for the bounded qualified kernel control layout. */
    }
    owner->descriptors[owner->facts.received_descriptors++] = descriptor;
}
static bool collect(struct hwt_linux_rights *owner, size_t length)
{
    size_t offset = 0;
    unsigned records = 0, rights_records = 0;
    bool shape = true;
    while (offset < length) {
        if (length - offset < sizeof(struct cmsghdr)) {
            owner->facts.ancillary_unknown = true; break;
        }
        struct cmsghdr header;
        memcpy(&header, owner->control + offset, sizeof(header));
        if (header.cmsg_len < CMSG_LEN(0) || header.cmsg_len > length - offset) {
            owner->facts.ancillary_unknown = true; break;
        }
        ++records;
        size_t bytes = header.cmsg_len - CMSG_LEN(0);
        const unsigned char *data = owner->control + offset + CMSG_LEN(0);
        bool rights = header.cmsg_level == SOL_SOCKET && header.cmsg_type == SCM_RIGHTS;
        bool pidfd = header.cmsg_level == SOL_SOCKET && header.cmsg_type == HWT_SCM_PIDFD;
        if (rights || pidfd) {
            if (rights) ++rights_records;
            if (pidfd) ++owner->facts.pidfd_records;
            bool layout = pidfd ? bytes == sizeof(int)
                : bytes != 0 && bytes % sizeof(int) == 0 && bytes / sizeof(int) <= HWT_MAX_RIGHTS;
            if (!layout) {
                /* A known tag alone cannot turn malformed metadata words into
                 * owned FDs. Retain uncertainty, but keep scanning independent
                 * later records at their already checked kernel boundaries. */
                owner->facts.ancillary_unknown = true;
            } else {
                for (size_t i = 0; i < bytes; i += sizeof(int)) {
                    int descriptor;
                    memcpy(&descriptor, data + i, sizeof(descriptor));
                    /* Linux PIDFD ancillary can contain a negative errno. */
                    if (pidfd && descriptor < 0) { owner->facts.pidfd_error_value = descriptor; continue; }
                    own_descriptor(owner, descriptor);
                }
            }
            if (!rights || bytes != 2 * sizeof(int)) shape = false;
        } else {
            shape = false;
            if (header.cmsg_level != SOL_SOCKET || header.cmsg_type != SCM_CREDENTIALS
                || bytes != sizeof(struct ucred)) owner->facts.ancillary_unknown = true;
        }
        size_t aligned = CMSG_ALIGN(header.cmsg_len);
        if (aligned >= length - offset) { offset = length; break; }
        offset += aligned;
    }
    return shape && records == 1 && rights_records == 1 && !owner->facts.ancillary_unknown;
}
int hwt_linux_rights_receive(struct hwt_linux_rights *owner, int socket_fd,
    const unsigned char expected_offer[HWT_RIGHTS_OFFER_BYTES])
{
    if (owner->facts.receive_claimed || owner->facts.closed) return EALREADY;
    owner->facts.receive_claimed = true;
    int failure = socket_valid(owner, socket_fd);
    if (failure != 0) return owner->facts.receive_error = failure;
    struct iovec payload = { owner->payload, sizeof(owner->payload) };
    struct msghdr message = { .msg_iov = &payload, .msg_iovlen = 1,
        .msg_control = owner->control, .msg_controllen = sizeof(owner->control) };
    ssize_t received = recvmsg(socket_fd, &message, MSG_DONTWAIT | MSG_CMSG_CLOEXEC);
    if (received < 0) return owner->facts.receive_error = errno;
    owner->facts.received = true;
    owner->facts.payload_bytes = received;
    owner->facts.message_flags = (unsigned)message.msg_flags;
    size_t control_bytes = message.msg_controllen;
    if (control_bytes > sizeof(owner->control)) {
        owner->facts.ancillary_unknown = true;
        control_bytes = sizeof(owner->control);
    }
    bool shape = collect(owner, control_bytes); /* Even zero bytes may install FDs. */
    if (!shape || ((unsigned)message.msg_flags & ~(unsigned)MSG_CMSG_CLOEXEC) != 0
        || received != HWT_RIGHTS_OFFER_BYTES || owner->facts.received_descriptors != 2
        || memcmp(owner->payload, expected_offer, HWT_RIGHTS_OFFER_BYTES) != 0)
        return owner->facts.receive_error = EBADMSG;
    owner->facts.accepted = true;
    return 0;
}
int hwt_linux_rights_move_mailbox(struct hwt_linux_rights *owner, struct hwt_linux_mailbox *destination,
    struct hwt_linux_object_identity expected_deadline, struct hwt_linux_object_identity expected_phase,
    const unsigned char startup_id[16], uint64_t frequency, int64_t startup_deadline)
{
    if (owner->facts.move_claimed || owner->facts.closed) return EALREADY;
    owner->facts.move_claimed = true;
    if (!owner->facts.accepted || owner->descriptors[0] < 0 || owner->descriptors[1] < 0)
        return owner->facts.move_error = ENOTCONN;
    int failure = hwt_linux_mailbox_take(destination, &owner->descriptors[0], &owner->descriptors[1],
        expected_deadline, expected_phase, startup_id, frequency, startup_deadline);
    owner->facts.moved = owner->descriptors[0] < 0 && owner->descriptors[1] < 0;
    owner->facts.move_error = failure;
    return failure;
}
int hwt_linux_rights_close(struct hwt_linux_rights *owner)
{
    owner->facts.closed = true;
    for (unsigned i = 0; i < owner->facts.received_descriptors; ++i) {
        int descriptor = owner->descriptors[i]; owner->descriptors[i] = -1;
        if (descriptor >= 0 && close(descriptor) != 0) {
            int error = errno;
            if (owner->facts.close_error == 0) owner->facts.close_error = error;
            unsigned index = owner->facts.unknown_descriptors++;
            owner->unknown[index].descriptor = descriptor; owner->unknown[index].error = error;
        }
    }
    owner->facts.released = !owner->facts.ancillary_unknown && owner->facts.unknown_descriptors == 0;
    return owner->facts.close_error != 0 ? owner->facts.close_error : owner->facts.ancillary_unknown ? EPROTO : 0;
}
int hwt_linux_rights_destroy(struct hwt_linux_rights *owner)
{
    if (!owner->facts.closed || !owner->facts.released) return EBUSY;
    free(owner); return 0;
}
