#define _GNU_SOURCE
#include "../rights_linux.h"
#include <dirent.h>
#include <errno.h>
#include <fcntl.h>
#include <linux/audit.h>
#include <linux/filter.h>
#include <linux/memfd.h>
#include <linux/seccomp.h>
#include <stddef.h>
#include <pthread.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/prctl.h>
#include <sys/resource.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/syscall.h>
#include <unistd.h>

#define CHECK(v) do { if (!(v)) { fprintf(stderr, "%s:%d: %s (errno=%d)\n", __FILE__, __LINE__, #v, errno); exit(1); } } while (0)
static const unsigned char offer[32] = { 42, 17 }, startup[16] = { 51 };
static const int extent_seals = F_SEAL_GROW | F_SEAL_SHRINK;
static const int final_seals = F_SEAL_GROW | F_SEAL_SHRINK | F_SEAL_FUTURE_WRITE | F_SEAL_SEAL;
#ifdef HWT_RIGHTS_DEFENSIVE_TEST
/* Test-only linker seam to exercise the defensive parser with real kernel
 * PIDFD records. Production preflight refuses this enabled socket option.
 * No production source macro, getter substitution or admission is enabled. */
static bool hide_pidfd_option;
static unsigned mutate_control;
static int metadata_sentinel;
extern int __real_getsockopt(int descriptor, int level, int name, void *value, socklen_t *length);
int __wrap_getsockopt(int descriptor, int level, int name, void *value, socklen_t *length)
{
    int result = __real_getsockopt(descriptor, level, name, value, length);
    if (hide_pidfd_option && result == 0 && level == SOL_SOCKET && name == 76 && *length == sizeof(int)) {
        int disabled = 0; memcpy(value, &disabled, sizeof(disabled));
    }
    return result;
}
extern ssize_t __real_recvmsg(int descriptor, struct msghdr *message, int flags);
ssize_t __wrap_recvmsg(int descriptor, struct msghdr *message, int flags)
{
    ssize_t result = __real_recvmsg(descriptor, message, flags);
    if (mutate_control && result >= 0) {
        struct cmsghdr *first = CMSG_FIRSTHDR(message);
        CHECK(first != NULL && first->cmsg_level == SOL_SOCKET && first->cmsg_type == SCM_CREDENTIALS);
        if (mutate_control == 1) first->cmsg_type = 0x7fff;
        else if (mutate_control == 2) first->cmsg_len = CMSG_LEN(0) - 1;
        else {
            CHECK(first->cmsg_len == CMSG_LEN(sizeof(struct ucred)));
            first->cmsg_type = mutate_control == 3 ? 4 : SCM_RIGHTS;
            /* Keep the next kernel record at the same aligned offset. The
             * sentinel belongs to this fixture, never to the received record. */
            if (mutate_control == 4) --first->cmsg_len;
            memcpy(CMSG_DATA(first), &metadata_sentinel, sizeof(metadata_sentinel));
        }
    }
    return result;
}
#endif
static unsigned count_fds(void)
{
    DIR *directory = opendir("/proc/self/fd"); CHECK(directory != NULL);
    unsigned count = 0; struct dirent *entry;
    while ((entry = readdir(directory)) != NULL) if (entry->d_name[0] != '.') ++count;
    CHECK(closedir(directory) == 0); return count;
}
static void pair(int sockets[2], int type)
{ CHECK(socketpair(AF_UNIX, type | SOCK_CLOEXEC, 0, sockets) == 0); }
static void close_pair(int sockets[2])
{ CHECK(close(sockets[0]) == 0 && close(sockets[1]) == 0); }
static int null_fd(void)
{ int descriptor = open("/dev/null", O_RDONLY | O_CLOEXEC); CHECK(descriptor >= 0); return descriptor; }
static void send_offer(int socket_fd, const unsigned char *payload, size_t bytes, const int *descriptors, unsigned count)
{
    _Alignas(struct cmsghdr) unsigned char control[CMSG_SPACE(253 * sizeof(int))] = { 0 };
    CHECK(count <= 253);
    struct iovec data = { (void *)payload, bytes };
    struct msghdr message = { .msg_iov = &data, .msg_iovlen = 1 };
    if (count != 0) {
        message.msg_control = control; message.msg_controllen = CMSG_SPACE(count * sizeof(int));
        struct cmsghdr *header = CMSG_FIRSTHDR(&message);
        CHECK(header != NULL); header->cmsg_level = SOL_SOCKET; header->cmsg_type = SCM_RIGHTS;
        header->cmsg_len = CMSG_LEN(count * sizeof(int));
        memcpy(CMSG_DATA(header), descriptors, count * sizeof(int));
    }
    CHECK(sendmsg(socket_fd, &message, MSG_NOSIGNAL) == (ssize_t)bytes);
}
static struct hwt_linux_rights *owner(void)
{ struct hwt_linux_rights *receipt = hwt_linux_rights_prepare(); CHECK(receipt != NULL); return receipt; }
static void release(struct hwt_linux_rights *receipt)
{
    CHECK(hwt_linux_rights_close(receipt) == 0);
    CHECK(hwt_linux_rights_snapshot(receipt).released);
    CHECK(hwt_linux_rights_close(receipt) == 0);
    CHECK(hwt_linux_rights_destroy(receipt) == 0);
}
struct root {
    int deadline, phase, readonly;
    struct hwt_deadline_page *deadline_view;
    struct hwt_phase_page *phase_view;
    struct hwt_linux_object_identity deadline_id, phase_id;
};
static struct hwt_linux_object_identity identity(int descriptor)
{
    struct stat value; CHECK(fstat(descriptor, &value) == 0);
    return (struct hwt_linux_object_identity) { (uint64_t)value.st_dev, (uint64_t)value.st_ino };
}
static struct root root_prepare(void)
{
    struct root root;
    root.deadline = (int)syscall(SYS_memfd_create, "rights-deadline", MFD_CLOEXEC | MFD_ALLOW_SEALING);
    root.phase = (int)syscall(SYS_memfd_create, "rights-phase", MFD_CLOEXEC | MFD_ALLOW_SEALING);
    CHECK(root.deadline >= 0 && root.phase >= 0);
    CHECK(ftruncate(root.deadline, HWT_MAILBOX_BYTES) == 0 && ftruncate(root.phase, HWT_MAILBOX_BYTES) == 0);
    root.deadline_view = mmap(NULL, HWT_MAILBOX_BYTES, PROT_READ | PROT_WRITE, MAP_SHARED, root.deadline, 0);
    root.phase_view = mmap(NULL, HWT_MAILBOX_BYTES, PROT_READ | PROT_WRITE, MAP_SHARED, root.phase, 0);
    CHECK(root.deadline_view != MAP_FAILED && root.phase_view != MAP_FAILED);
    CHECK(hwt_mailbox_initialize(root.deadline_view, root.phase_view, startup, 1000000000, 500));
    CHECK(fcntl(root.deadline, F_ADD_SEALS, extent_seals) == 0 && fcntl(root.phase, F_ADD_SEALS, extent_seals) == 0);
    char path[64]; CHECK(snprintf(path, sizeof(path), "/proc/self/fd/%d", root.deadline) > 0);
    root.readonly = open(path, O_RDONLY | O_CLOEXEC); CHECK(root.readonly >= 0);
    root.deadline_id = identity(root.deadline); root.phase_id = identity(root.phase);
    return root;
}
static void root_close(struct root *root)
{
    CHECK(munmap(root->deadline_view, HWT_MAILBOX_BYTES) == 0 && munmap(root->phase_view, HWT_MAILBOX_BYTES) == 0);
    CHECK(close(root->readonly) == 0 && close(root->phase) == 0 && close(root->deadline) == 0);
}
static void mailbox_close(struct hwt_linux_mailbox *mailbox)
{ CHECK(hwt_linux_mailbox_close(mailbox) == 0 && hwt_linux_mailbox_destroy(mailbox) == 0); }
static int move(struct hwt_linux_rights *receipt, struct hwt_linux_mailbox *mailbox, struct root *root, bool wrong)
{
    struct hwt_linux_object_identity expected = root->deadline_id;
    if (wrong) ++expected.inode;
    return hwt_linux_rights_move_mailbox(receipt, mailbox, expected, root->phase_id, startup, 1000000000, 500);
}
static void valid_mapping(void)
{
    unsigned before = count_fds();
    struct root root = root_prepare(); int sockets[2]; pair(sockets, SOCK_SEQPACKET);
    struct hwt_linux_rights *receipt = owner();
    struct hwt_linux_mailbox *mailbox = hwt_linux_mailbox_prepare(); CHECK(mailbox != NULL);
    int descriptors[] = { root.readonly, root.phase };
    send_offer(sockets[0], offer, sizeof(offer), descriptors, 2);
    unsigned baseline = count_fds();
    CHECK(hwt_linux_rights_receive(receipt, sockets[1], offer) == 0);
    struct hwt_linux_rights_facts facts = hwt_linux_rights_snapshot(receipt);
    CHECK(facts.accepted && facts.received_descriptors == 2 && facts.owned_descriptors == 2);
    CHECK((facts.message_flags & ~(unsigned)MSG_CMSG_CLOEXEC) == 0 && count_fds() == baseline + 2);
    printf("PROBE successful-recv flags=0x%x\n", facts.message_flags);
    CHECK(move(receipt, mailbox, &root, false) == 0);
    CHECK(hwt_linux_rights_snapshot(receipt).moved && hwt_linux_rights_snapshot(receipt).owned_descriptors == 0);
    struct hwt_mailbox_view view = hwt_linux_mailbox_view(mailbox);
    CHECK(view.deadline != NULL && view.phase != NULL);
    CHECK(fcntl(root.deadline, F_ADD_SEALS, final_seals) == 0 && fcntl(root.phase, F_ADD_SEALS, final_seals) == 0);
    CHECK(hwt_linux_mailbox_verify_seals(mailbox) == 0);
    CHECK(hwt_mailbox_root_retire(root.deadline_view, 300, true));
    CHECK(hwt_mailbox_read(view).ordinary_cut);
    CHECK(hwt_linux_rights_receive(receipt, sockets[1], offer) == EALREADY);
    CHECK(move(receipt, mailbox, &root, false) == EALREADY);
    release(receipt); CHECK(count_fds() == baseline + 2); /* Destination still owns both. */
    mailbox_close(mailbox); CHECK(count_fds() == baseline);
    close_pair(sockets); root_close(&root); CHECK(count_fds() == before);
}
static void refused_payload(unsigned mode)
{
    unsigned before = count_fds(); int sockets[2]; pair(sockets, SOCK_SEQPACKET);
    int descriptor = null_fd(), fds[] = { descriptor, descriptor };
    unsigned char bytes[33]; memcpy(bytes, offer, sizeof(offer)); bytes[32] = 0;
    size_t length = mode == 0 ? 0 : mode == 1 ? 31 : mode == 2 ? 33 : 32;
    if (mode == 3) bytes[0] ^= 1;
    send_offer(sockets[0], bytes, length, fds, 2);
    unsigned baseline = count_fds(); struct hwt_linux_rights *receipt = owner();
    CHECK(hwt_linux_rights_receive(receipt, sockets[1], offer) == EBADMSG);
    struct hwt_linux_rights_facts facts = hwt_linux_rights_snapshot(receipt);
    CHECK(facts.received && !facts.accepted && facts.received_descriptors == 2 && count_fds() == baseline + 2);
    CHECK(!facts.ancillary_unknown);
    if (mode == 0) CHECK(facts.payload_bytes == 0);
    if (mode == 2) CHECK(facts.message_flags & MSG_TRUNC);
    release(receipt); CHECK(count_fds() == baseline);
    CHECK(close(descriptor) == 0); close_pair(sockets); CHECK(count_fds() == before);
}
static void wrong_counts(void)
{
    const unsigned counts[] = { 0, 1, 3, 253 };
    for (unsigned n = 0; n < sizeof(counts) / sizeof(counts[0]); ++n) {
        unsigned before = count_fds(); int sockets[2]; pair(sockets, SOCK_SEQPACKET);
        int descriptor = null_fd(), fds[253]; for (unsigned i = 0; i < 253; ++i) fds[i] = descriptor;
        struct hwt_linux_rights *receipt = owner();
        send_offer(sockets[0], offer, sizeof(offer), fds, counts[n]); unsigned baseline = count_fds();
        CHECK(hwt_linux_rights_receive(receipt, sockets[1], offer) == EBADMSG);
        struct hwt_linux_rights_facts facts = hwt_linux_rights_snapshot(receipt);
        CHECK(!facts.accepted && !facts.ancillary_unknown && facts.received_descriptors == counts[n]);
        CHECK(count_fds() == baseline + counts[n]); release(receipt); CHECK(count_fds() == baseline);
        CHECK(close(descriptor) == 0); close_pair(sockets); CHECK(count_fds() == before);
    }
}
static void credentials_before_rights(void)
{
    unsigned before = count_fds(); int sockets[2]; pair(sockets, SOCK_SEQPACKET);
    int enabled = 1; CHECK(setsockopt(sockets[1], SOL_SOCKET, SO_PASSCRED, &enabled, sizeof(enabled)) == 0);
    int descriptor = null_fd(), fds[] = { descriptor, descriptor };
    send_offer(sockets[0], offer, sizeof(offer), fds, 2); unsigned baseline = count_fds();
    struct hwt_linux_rights *receipt = owner();
    CHECK(hwt_linux_rights_receive(receipt, sockets[1], offer) == EBADMSG);
    CHECK(hwt_linux_rights_snapshot(receipt).received_descriptors == 2);
    CHECK(!hwt_linux_rights_snapshot(receipt).ancillary_unknown && count_fds() == baseline + 2);
    release(receipt); CHECK(count_fds() == baseline);
    CHECK(close(descriptor) == 0); close_pair(sockets); CHECK(count_fds() == before);
}
static void terminal_and_empty(void)
{
    int sockets[2]; pair(sockets, SOCK_SEQPACKET);
    struct hwt_linux_rights *receipt = owner();
    CHECK(hwt_linux_rights_destroy(receipt) == EBUSY);
    CHECK(hwt_linux_rights_receive(receipt, sockets[1], offer) == EAGAIN);
    CHECK(!hwt_linux_rights_snapshot(receipt).received);
    CHECK(hwt_linux_rights_receive(receipt, sockets[1], offer) == EALREADY); release(receipt);
    close_pair(sockets); pair(sockets, SOCK_SEQPACKET);
    receipt = owner(); CHECK(hwt_linux_rights_close(receipt) == 0);
    CHECK(hwt_linux_rights_receive(receipt, sockets[1], offer) == EALREADY);
    CHECK(hwt_linux_rights_move_mailbox(receipt, NULL, (struct hwt_linux_object_identity){0},
        (struct hwt_linux_object_identity){0}, startup, 1, 1) == EALREADY);
    CHECK(hwt_linux_rights_destroy(receipt) == 0);
    close_pair(sockets); pair(sockets, SOCK_SEQPACKET);
    CHECK(shutdown(sockets[0], SHUT_WR) == 0); receipt = owner();
    CHECK(hwt_linux_rights_receive(receipt, sockets[1], offer) == EBADMSG);
    CHECK(hwt_linux_rights_snapshot(receipt).received_descriptors == 0); release(receipt);
    close_pair(sockets);
    pair(sockets, SOCK_DGRAM); receipt = owner();
    CHECK(hwt_linux_rights_receive(receipt, sockets[1], offer) == EPROTOTYPE);
    CHECK(!hwt_linux_rights_snapshot(receipt).received); release(receipt); close_pair(sockets);
}
static void move_refusals(void)
{
    unsigned before = count_fds();
    for (unsigned wrong = 0; wrong < 2; ++wrong) {
        struct root root = root_prepare(); int sockets[2]; pair(sockets, SOCK_SEQPACKET);
        struct hwt_linux_rights *receipt = owner();
        struct hwt_linux_mailbox *mailbox = hwt_linux_mailbox_prepare(); CHECK(mailbox != NULL);
        if (!wrong) CHECK(hwt_linux_mailbox_close(mailbox) == 0);
        int fds[] = { root.readonly, root.phase }; send_offer(sockets[0], offer, sizeof(offer), fds, 2);
        unsigned baseline = count_fds(); CHECK(hwt_linux_rights_receive(receipt, sockets[1], offer) == 0);
        CHECK(move(receipt, mailbox, &root, wrong != 0) == (wrong ? EINVAL : EALREADY));
        struct hwt_linux_rights_facts facts = hwt_linux_rights_snapshot(receipt);
        CHECK(facts.moved == (wrong != 0) && facts.owned_descriptors == (wrong ? 0U : 2U));
        CHECK(hwt_linux_mailbox_snapshot(mailbox).descriptors_taken == (wrong != 0));
        CHECK(move(receipt, mailbox, &root, false) == EALREADY);
        release(receipt); CHECK(count_fds() == baseline + (wrong ? 2U : 0U));
        mailbox_close(mailbox); CHECK(count_fds() == baseline);
        close_pair(sockets); root_close(&root);
    }
    CHECK(count_fds() == before);
}
static bool enable_pidfd(int socket_fd)
{
    int enabled = 0;
    socklen_t bytes = sizeof(enabled);
    if (getsockopt(socket_fd, SOL_SOCKET, 76, &enabled, &bytes) != 0) {
        CHECK(errno == ENOPROTOOPT);
        return false;
    }
    CHECK(bytes == sizeof(enabled) && enabled == 0);
    enabled = 1;
    CHECK(setsockopt(socket_fd, SOL_SOCKET, 76, &enabled, sizeof(enabled)) == 0);
    return true;
}
static bool pidfd_preflight(void)
{
    unsigned before = count_fds(); int sockets[2]; pair(sockets, SOCK_SEQPACKET);
    if (!enable_pidfd(sockets[1])) { close_pair(sockets); return false; }
    send_offer(sockets[0], offer, sizeof(offer), NULL, 0); unsigned baseline = count_fds();
    struct hwt_linux_rights *receipt = owner();
    CHECK(hwt_linux_rights_receive(receipt, sockets[1], offer) == EACCES);
    CHECK(!hwt_linux_rights_snapshot(receipt).received && count_fds() == baseline);
    release(receipt); int enabled = 0;
    CHECK(setsockopt(sockets[1], SOL_SOCKET, 76, &enabled, sizeof(enabled)) == 0);
    unsigned char returned[32]; CHECK(recv(sockets[1], returned, sizeof(returned), MSG_DONTWAIT) == sizeof(returned));
    CHECK(memcmp(returned, offer, sizeof(offer)) == 0 && count_fds() == baseline);
    close_pair(sockets); CHECK(count_fds() == before);
    return true;
}
static void limited_descriptors(unsigned available)
{
    unsigned before = count_fds(); int sockets[2]; pair(sockets, SOCK_SEQPACKET);
    int descriptor = null_fd(), sent[] = { descriptor, descriptor, descriptor };
    struct hwt_linux_rights *receipt = owner(); send_offer(sockets[0], offer, sizeof(offer), sent, 3);
    unsigned baseline = count_fds(); struct rlimit original; CHECK(getrlimit(RLIMIT_NOFILE, &original) == 0);
    struct rlimit limit = original; CHECK(limit.rlim_cur >= 64); limit.rlim_cur = 64;
    CHECK(setrlimit(RLIMIT_NOFILE, &limit) == 0);
    int fill[64]; unsigned count = 0;
    for (;;) { int fd = open("/dev/null", O_RDONLY | O_CLOEXEC); if (fd < 0) { CHECK(errno == EMFILE); break; } CHECK(count < 64); fill[count++] = fd; }
    CHECK(count >= available);
    for (unsigned i = 0; i < available; ++i) { CHECK(close(fill[count - 1]) == 0); fill[--count] = -1; }
    CHECK(hwt_linux_rights_receive(receipt, sockets[1], offer) == EBADMSG);
    struct hwt_linux_rights_facts facts = hwt_linux_rights_snapshot(receipt);
    CHECK(facts.received && !facts.accepted && facts.received_descriptors == available && facts.owned_descriptors == available);
    CHECK(facts.payload_bytes == sizeof(offer) && (facts.message_flags & MSG_CTRUNC) && !facts.ancillary_unknown);
    CHECK(setrlimit(RLIMIT_NOFILE, &original) == 0);
    for (unsigned i = 0; i < count; ++i) CHECK(close(fill[i]) == 0);
    CHECK(count_fds() == baseline + available); release(receipt); CHECK(count_fds() == baseline);
    CHECK(close(descriptor) == 0); close_pair(sockets); CHECK(count_fds() == before);
    printf("PROBE CTRUNC offered=3 installed=%u flags=0x%x\n", available, facts.message_flags);
}
static void denied_close(void)
{
    int sockets[2]; pair(sockets, SOCK_SEQPACKET); int descriptor = null_fd(), sent[] = { descriptor, descriptor };
    int target = fcntl(descriptor, F_DUPFD_CLOEXEC, 3); CHECK(target >= 0 && close(target) == 0);
    struct hwt_linux_rights *receipt = owner(); send_offer(sockets[0], offer, sizeof(offer), sent, 2);
    CHECK(hwt_linux_rights_receive(receipt, sockets[1], offer) == 0 && fcntl(target, F_GETFD) >= 0);
    struct sock_filter instructions[] = {
        BPF_STMT(BPF_LD | BPF_W | BPF_ABS, offsetof(struct seccomp_data, arch)),
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, AUDIT_ARCH_X86_64, 1, 0),
        BPF_STMT(BPF_RET | BPF_K, SECCOMP_RET_KILL_PROCESS),
        BPF_STMT(BPF_LD | BPF_W | BPF_ABS, offsetof(struct seccomp_data, nr)),
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, SYS_close, 0, 3),
        BPF_STMT(BPF_LD | BPF_W | BPF_ABS, offsetof(struct seccomp_data, args[0])),
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, (unsigned)target, 0, 1),
        BPF_STMT(BPF_RET | BPF_K, SECCOMP_RET_ERRNO | EINTR),
        BPF_STMT(BPF_RET | BPF_K, SECCOMP_RET_ALLOW),
    };
    struct sock_fprog program = { (unsigned short)(sizeof(instructions) / sizeof(instructions[0])), instructions };
    CHECK(prctl(PR_SET_NO_NEW_PRIVS, 1UL, 0UL, 0UL, 0UL) == 0);
    CHECK(prctl(PR_SET_SECCOMP, (unsigned long)SECCOMP_MODE_FILTER, (unsigned long)(uintptr_t)&program, 0UL, 0UL) == 0);
    unsigned baseline = count_fds();
    CHECK(hwt_linux_rights_close(receipt) == EINTR);
    struct hwt_linux_rights_facts facts = hwt_linux_rights_snapshot(receipt);
    CHECK(facts.unknown_descriptors == 1 && facts.owned_descriptors == 0 && !facts.released);
    CHECK(count_fds() == baseline - 1 && fcntl(target, F_GETFD) >= 0);
    CHECK(hwt_linux_rights_close(receipt) == EINTR && hwt_linux_rights_snapshot(receipt).unknown_descriptors == 1);
    CHECK(hwt_linux_rights_destroy(receipt) == EBUSY);
    CHECK(hwt_linux_rights_receive(receipt, sockets[1], offer) == EALREADY);
    CHECK(close(descriptor) == 0); close_pair(sockets);
    /* Dedicated process deliberately exits with the retained unresolved FD. */
}
static void actual_rights_fd_zero(void)
{
    int sockets[2]; pair(sockets, SOCK_SEQPACKET); int descriptor = null_fd(), sent[] = { descriptor, descriptor };
    struct hwt_linux_rights *receipt = owner();
    send_offer(sockets[0], offer, sizeof(offer), sent, 2);
    CHECK(close(STDIN_FILENO) == 0); unsigned baseline = count_fds();
    CHECK(hwt_linux_rights_receive(receipt, sockets[1], offer) == 0);
    CHECK(fcntl(STDIN_FILENO, F_GETFD) == FD_CLOEXEC && count_fds() == baseline + 2);
    release(receipt); CHECK(count_fds() == baseline);
    CHECK(fcntl(STDIN_FILENO, F_GETFD) == -1 && errno == EBADF);
    CHECK(close(descriptor) == 0); close_pair(sockets);
}
#ifdef HWT_RIGHTS_DEFENSIVE_TEST
static void unknown_control(unsigned mode)
{
    int sockets[2]; pair(sockets, SOCK_SEQPACKET);
    int enabled = 1; CHECK(setsockopt(sockets[1], SOL_SOCKET, SO_PASSCRED, &enabled, sizeof(enabled)) == 0);
    int descriptor = null_fd(), sent[] = { descriptor, descriptor };
    int sentinel = mode >= 3 ? null_fd() : -1;
    struct hwt_linux_rights *receipt = owner();
    send_offer(sockets[0], offer, sizeof(offer), sent, 2); unsigned baseline = count_fds();
    metadata_sentinel = sentinel;
    mutate_control = mode;
    CHECK(hwt_linux_rights_receive(receipt, sockets[1], offer) == EBADMSG);
    mutate_control = 0;
    struct hwt_linux_rights_facts facts = hwt_linux_rights_snapshot(receipt);
    CHECK(facts.received && !facts.accepted && facts.ancillary_unknown);
    CHECK(facts.received_descriptors == (mode == 2 ? 0U : 2U) && count_fds() == baseline + 2);
    CHECK(hwt_linux_rights_close(receipt) == EPROTO && !hwt_linux_rights_snapshot(receipt).released);
    CHECK(count_fds() == baseline + (mode == 2 ? 2U : 0U));
    if (sentinel >= 0) CHECK(fcntl(sentinel, F_GETFD) == FD_CLOEXEC && close(sentinel) == 0);
    CHECK(hwt_linux_rights_close(receipt) == EPROTO && hwt_linux_rights_destroy(receipt) == EBUSY);
    CHECK(close(descriptor) == 0); close_pair(sockets);
    puts("PROBE TEST-ONLY control mutation retains unresolved ancillary ownership until dedicated process exit");
}
static bool actual_defensive_pidfd(bool exhausted)
{
    int sockets[2]; pair(sockets, SOCK_SEQPACKET);
    if (!enable_pidfd(sockets[1])) { close_pair(sockets); return false; }
    struct hwt_linux_rights *receipt = owner(); send_offer(sockets[0], offer, sizeof(offer), NULL, 0);
    int fill[64]; unsigned count = 0; struct rlimit original;
    if (exhausted) {
        CHECK(getrlimit(RLIMIT_NOFILE, &original) == 0 && original.rlim_cur >= 64);
        struct rlimit limit = original; limit.rlim_cur = 64; CHECK(setrlimit(RLIMIT_NOFILE, &limit) == 0);
        for (;;) { int fd = open("/dev/null", O_RDONLY | O_CLOEXEC); if (fd < 0) { CHECK(errno == EMFILE); break; } CHECK(count < 64); fill[count++] = fd; }
    } else CHECK(close(STDIN_FILENO) == 0);
    hide_pidfd_option = true;
    CHECK(hwt_linux_rights_receive(receipt, sockets[1], offer) == EBADMSG);
    hide_pidfd_option = false;
    struct hwt_linux_rights_facts facts = hwt_linux_rights_snapshot(receipt);
    CHECK(facts.received && !facts.accepted && !facts.ancillary_unknown && facts.pidfd_records == 1);
    CHECK(facts.received_descriptors == (exhausted ? 0U : 1U));
    CHECK(facts.pidfd_error_value == (exhausted ? -EMFILE : 0));
    CHECK(!(facts.message_flags & MSG_CTRUNC));
    if (exhausted) {
        CHECK(setrlimit(RLIMIT_NOFILE, &original) == 0);
        for (unsigned i = 0; i < count; ++i) CHECK(close(fill[i]) == 0);
    } else CHECK(fcntl(STDIN_FILENO, F_GETFD) == FD_CLOEXEC);
    release(receipt);
    if (!exhausted) CHECK(fcntl(STDIN_FILENO, F_GETFD) == -1 && errno == EBADF);
    close_pair(sockets);
    printf("PROBE real PIDFD ancillary installed=%u errorValue=%d (TEST-ONLY preflight getter seam)\n", facts.received_descriptors, facts.pidfd_error_value);
    return true;
}
#endif
static int pidfd_case(bool supported, unsigned number)
{
    if (supported) { printf("PASS rights-%02u\n", number); return 0; }
    printf("UNVERIFIED rights-%02u | SO_PASSPIDFD unavailable (ENOPROTOOPT)\n", number);
    return 77;
}
int main(int argc, char **argv)
{
    CHECK(pthread_setcancelstate(PTHREAD_CANCEL_DISABLE, NULL) == 0);
    struct rlimit no_core = { 0, 0 }; CHECK(setrlimit(RLIMIT_CORE, &no_core) == 0);
    if (argc == 2 && strcmp(argv[1], "--fd-zero") == 0) { actual_rights_fd_zero(); puts("PASS rights-14"); return 0; }
    if (argc == 2 && strcmp(argv[1], "--pidfd-preflight") == 0) return pidfd_case(pidfd_preflight(), 21);
#ifdef HWT_RIGHTS_DEFENSIVE_TEST
    if (argc == 2 && strcmp(argv[1], "--unknown-control") == 0) { unknown_control(1); puts("PASS rights-17"); return 0; }
    if (argc == 2 && strcmp(argv[1], "--malformed-control") == 0) { unknown_control(2); puts("PASS rights-18"); return 0; }
    if (argc == 2 && strcmp(argv[1], "--pidfd-zero") == 0) return pidfd_case(actual_defensive_pidfd(false), 15);
    if (argc == 2 && strcmp(argv[1], "--pidfd-error") == 0) return pidfd_case(actual_defensive_pidfd(true), 16);
    if (argc == 2 && strcmp(argv[1], "--malformed-pidfd") == 0) { unknown_control(3); puts("PASS rights-19"); return 0; }
    if (argc == 2 && strcmp(argv[1], "--malformed-rights") == 0) { unknown_control(4); puts("PASS rights-20"); return 0; }
#endif
    if (argc == 2 && strcmp(argv[1], "--close-deny") == 0) { denied_close(); puts("PASS rights-13"); return 0; }
    if (argc == 2 && strncmp(argv[1], "--limit-", 8) == 0) {
        CHECK(strlen(argv[1]) == 9 && argv[1][8] >= '0' && argv[1][8] <= '2');
        unsigned room = (unsigned)(argv[1][8] - '0'); limited_descriptors(room);
        printf("PASS rights-%02u\n", 10U + room); return 0;
    }
    CHECK(argc == 1);
    valid_mapping(); puts("PASS rights-01");
    refused_payload(0); puts("PASS rights-02");
    refused_payload(1); puts("PASS rights-03");
    refused_payload(2); puts("PASS rights-04");
    refused_payload(3); puts("PASS rights-05");
    wrong_counts(); puts("PASS rights-06");
    credentials_before_rights(); puts("PASS rights-07");
    terminal_and_empty(); puts("PASS rights-08");
    move_refusals(); puts("PASS rights-09");
    return 0;
}
