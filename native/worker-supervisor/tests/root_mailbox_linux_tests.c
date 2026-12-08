#define _GNU_SOURCE
#include "../root_mailbox_linux.h"
#include "../rights_linux.h"

#include <errno.h>
#include <fcntl.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/socket.h>
#include <unistd.h>

#define CHECK(value) do { if (!(value)) { \
    fprintf(stderr, "%s:%d: %s (errno=%d)\n", __FILE__, __LINE__, #value, errno); exit(1); } } while (0)
static const unsigned char startup[16] = { 42 };
static const unsigned char offer_bytes[HWT_RIGHTS_OFFER_BYTES] = { 7 };
static const uint64_t frequency = 1000000000;
static const int64_t deadline = 500;
static const int final_seals = F_SEAL_GROW | F_SEAL_SHRINK | F_SEAL_FUTURE_WRITE | F_SEAL_SEAL;

static struct hwt_linux_root_mailbox *root_storage(void)
{
    struct hwt_linux_root_mailbox *root = hwt_linux_root_mailbox_prepare();
    CHECK(root != NULL);
    CHECK(hwt_linux_root_mailbox_create(root, startup, frequency, deadline) == 0);
    return root;
}

static struct hwt_linux_mailbox_offer borrow_offer(struct hwt_linux_root_mailbox *root)
{
    struct hwt_linux_mailbox_offer offer;
    CHECK(hwt_linux_root_mailbox_offer(root, &offer) == 0);
    return offer;
}

static void release_root(struct hwt_linux_root_mailbox *root)
{
    CHECK(hwt_linux_root_mailbox_close(root) == 0);
    CHECK(hwt_linux_root_mailbox_snapshot(root).released);
    CHECK(hwt_linux_root_mailbox_view(root).deadline == NULL);
    CHECK(hwt_linux_root_mailbox_deadline(root) == NULL);
    CHECK(hwt_linux_root_mailbox_close(root) == 0);
    CHECK(hwt_linux_root_mailbox_destroy(root) == 0);
}

static void send_test_offer(int socket_fd, struct hwt_linux_mailbox_offer offer)
{
    unsigned char payload[sizeof(offer_bytes)];
    memcpy(payload, offer_bytes, sizeof(payload));
    struct iovec iov = { .iov_base = payload, .iov_len = sizeof(payload) };
    union { struct cmsghdr align; unsigned char bytes[CMSG_SPACE(2 * sizeof(int))]; } ancillary = {0};
    struct msghdr message = { .msg_iov = &iov, .msg_iovlen = 1,
        .msg_control = ancillary.bytes, .msg_controllen = sizeof(ancillary.bytes) };
    struct cmsghdr *control = CMSG_FIRSTHDR(&message);
    CHECK(control != NULL);
    control->cmsg_level = SOL_SOCKET;
    control->cmsg_type = SCM_RIGHTS;
    control->cmsg_len = CMSG_LEN(2 * sizeof(int));
    const int descriptors[2] = { offer.deadline_read_only, offer.phase_read_write };
    memcpy(CMSG_DATA(control), descriptors, sizeof(descriptors));
    CHECK(sendmsg(socket_fd, &message, MSG_DONTWAIT | MSG_NOSIGNAL) == sizeof(payload));
}

static int reopen_read_write(int descriptor)
{
    char path[64];
    int length = snprintf(path, sizeof(path), "/proc/self/fd/%d", descriptor);
    CHECK(length > 0 && (size_t)length < sizeof(path));
    return open(path, O_RDWR | O_CLOEXEC);
}

static void read_and_seal_exact_objects(void)
{
    struct hwt_linux_root_mailbox *root = root_storage();
    struct hwt_linux_rights *rights = hwt_linux_rights_prepare();
    struct hwt_linux_mailbox *remote = hwt_linux_mailbox_prepare();
    CHECK(rights != NULL && remote != NULL);
    int sockets[2];
    CHECK(socketpair(AF_UNIX, SOCK_SEQPACKET | SOCK_CLOEXEC, 0, sockets) == 0);
    struct hwt_linux_mailbox_offer offered = borrow_offer(root), refused = offered;
    CHECK(hwt_linux_root_mailbox_offer(root, &refused) == EALREADY);
    CHECK(refused.deadline_read_only == -1 && refused.phase_read_write == -1);
    CHECK((fcntl(offered.deadline_read_only, F_GETFL) & O_ACCMODE) == O_RDONLY);
    CHECK((fcntl(offered.phase_read_write, F_GETFL) & O_ACCMODE) == O_RDWR);
    CHECK(fcntl(offered.deadline_read_only, F_GETFD) == FD_CLOEXEC);
    CHECK(fcntl(offered.phase_read_write, F_GETFD) == FD_CLOEXEC);
    CHECK(pwrite(offered.deadline_read_only, "x", 1, 0) < 0 && errno == EBADF);
    CHECK(mmap(NULL, HWT_MAILBOX_BYTES, PROT_READ | PROT_WRITE, MAP_SHARED,
        offered.deadline_read_only, 0) == MAP_FAILED && errno == EACCES);

    send_test_offer(sockets[0], offered);
    CHECK(hwt_linux_rights_receive(rights, sockets[1], offer_bytes) == 0);
    CHECK(hwt_linux_rights_move_mailbox(rights, remote, offered.deadline_identity,
        offered.phase_identity, startup, frequency, deadline) == 0);
    CHECK(hwt_linux_mailbox_snapshot(remote).header_valid);
    CHECK(!hwt_linux_root_mailbox_snapshot(root).final_seals_verified);
    CHECK(hwt_linux_root_mailbox_finalize(root) == 0);
    CHECK(hwt_linux_root_mailbox_snapshot(root).final_seals_verified);
    CHECK(hwt_linux_root_mailbox_finalize(root) == EALREADY);
    CHECK(hwt_linux_mailbox_verify_seals(remote) == 0);

    int renewed_deadline = reopen_read_write(offered.deadline_read_only);
    CHECK(renewed_deadline >= 0);
    const int mutable_exposures[] = { renewed_deadline, offered.phase_read_write };
    for (size_t index = 0; index < sizeof(mutable_exposures) / sizeof(mutable_exposures[0]); ++index) {
        int fd = mutable_exposures[index];
        CHECK((fcntl(fd, F_GET_SEALS) & final_seals) == final_seals);
        CHECK(pwrite(fd, "x", 1, 0) < 0 && errno == EPERM);
        CHECK(ftruncate(fd, 0) < 0 && errno == EPERM);
        CHECK(ftruncate(fd, HWT_MAILBOX_BYTES * 2) < 0 && errno == EPERM);
        CHECK(mmap(NULL, HWT_MAILBOX_BYTES, PROT_READ | PROT_WRITE, MAP_SHARED, fd, 0)
            == MAP_FAILED && errno == EPERM);
    }
    CHECK(close(renewed_deadline) == 0);
    CHECK(hwt_mailbox_root_retire(hwt_linux_root_mailbox_deadline(root), 600, true));
    struct hwt_mailbox_view native_view = hwt_linux_mailbox_view(remote);
    CHECK(hwt_mailbox_read(native_view).ordinary_cut && hwt_mailbox_read(native_view).earliest_retirement == 600);
    CHECK(hwt_mailbox_commit(native_view, HWT_PHASE_ACTOR_NATIVE, HWT_PHASE_NATIVE_EXACT_EXIT).won);
    CHECK(hwt_mailbox_read(hwt_linux_root_mailbox_view(root)).phase == HWT_PHASE_NATIVE_EXACT_EXIT);

    CHECK(close(sockets[0]) == 0 && close(sockets[1]) == 0);
    CHECK(hwt_linux_rights_close(rights) == 0 && hwt_linux_rights_destroy(rights) == 0);
    CHECK(hwt_linux_mailbox_close(remote) == 0 && hwt_linux_mailbox_destroy(remote) == 0);
    release_root(root);
    CHECK(fcntl(offered.deadline_read_only, F_GETFD) < 0 && errno == EBADF);
    CHECK(fcntl(offered.phase_read_write, F_GETFD) < 0 && errno == EBADF);
}

static void premature_and_failed_setup_are_terminal(void)
{
    struct hwt_linux_root_mailbox *root = hwt_linux_root_mailbox_prepare();
    CHECK(root != NULL && hwt_linux_root_mailbox_destroy(root) == EBUSY);
    struct hwt_linux_mailbox_offer offer;
    CHECK(hwt_linux_root_mailbox_offer(root, &offer) == ENOTCONN);
    CHECK(offer.deadline_read_only == -1 && offer.phase_read_write == -1);
    CHECK(hwt_linux_root_mailbox_create(root, startup, frequency, deadline) == EALREADY);
    CHECK(hwt_linux_root_mailbox_finalize(root) == ENOTCONN);
    release_root(root);

    root = root_storage();
    CHECK(hwt_linux_root_mailbox_finalize(root) == ENOTCONN);
    CHECK(hwt_linux_root_mailbox_offer(root, &offer) == EALREADY);
    CHECK(hwt_linux_root_mailbox_finalize(root) == EALREADY);
    release_root(root);

    root = hwt_linux_root_mailbox_prepare();
    CHECK(root != NULL);
    CHECK(hwt_linux_root_mailbox_create(root, startup, 0, deadline) == EINVAL);
    struct hwt_linux_root_mailbox_facts facts = hwt_linux_root_mailbox_snapshot(root);
    CHECK(facts.setup_error == EINVAL && facts.creation_claimed && !facts.ready);
    CHECK(hwt_linux_root_mailbox_create(root, startup, frequency, deadline) == EALREADY);
    CHECK(hwt_linux_root_mailbox_offer(root, &offer) == ENOTCONN);
    release_root(root);
}

static void partial_sealing_cannot_rearm_or_hide_sibling(void)
{
    struct hwt_linux_root_mailbox *root = root_storage();
    struct hwt_linux_mailbox_offer offer = borrow_offer(root);
    int deadline_writer = reopen_read_write(offer.deadline_read_only);
    CHECK(deadline_writer >= 0);
    CHECK(fcntl(deadline_writer, F_ADD_SEALS, F_SEAL_SEAL) == 0);
    CHECK(hwt_linux_root_mailbox_finalize(root) == EPERM);
    struct hwt_linux_root_mailbox_facts facts = hwt_linux_root_mailbox_snapshot(root);
    CHECK(facts.deadline_seal_error == EPERM && facts.phase_seal_error == 0);
    CHECK(facts.finalization_claimed && !facts.final_seals_verified);
    CHECK((fcntl(offer.phase_read_write, F_GET_SEALS) & final_seals) == final_seals);
    CHECK(hwt_linux_root_mailbox_finalize(root) == EALREADY);
    CHECK(close(deadline_writer) == 0);
    release_root(root);
}

#ifdef HWT_ROOT_MAILBOX_FAULT
static int refused_fd = -1;
static const void *refused_address;
static unsigned close_denials, unmap_denials;
extern int __real_close(int fd);
extern int __real_munmap(void *address, size_t length);
int __wrap_close(int fd)
{
    if (fd != refused_fd) return __real_close(fd);
    ++close_denials;
    errno = EINTR;
    return -1;
}
int __wrap_munmap(void *address, size_t length)
{
    if (address != refused_address) return __real_munmap(address, length);
    ++unmap_denials;
    errno = EIO;
    return -1;
}
static void uncertain_release_keeps_actual_obligations(void)
{
    struct hwt_linux_root_mailbox *root = root_storage();
    struct hwt_linux_mailbox_offer offer = borrow_offer(root);
    struct hwt_mailbox_view view = hwt_linux_root_mailbox_view(root);
    refused_fd = offer.deadline_read_only;
    refused_address = view.phase;
    CHECK(hwt_linux_root_mailbox_close(root) == EIO);
    struct hwt_linux_root_mailbox_facts facts = hwt_linux_root_mailbox_snapshot(root);
    CHECK(facts.unknown_resources == 2 && facts.unmap_error == EIO && facts.close_error == EINTR);
    CHECK(!facts.released && !facts.ready && hwt_linux_root_mailbox_destroy(root) == EBUSY);
    CHECK(hwt_linux_root_mailbox_close(root) == EIO);
    CHECK(close_denials == 1 && unmap_denials == 1);
    CHECK(fcntl(offer.phase_read_write, F_GETFD) < 0 && errno == EBADF);
    CHECK(fcntl(refused_fd, F_GETFD) == FD_CLOEXEC);
    unsigned char residency;
    CHECK(mincore(view.phase, HWT_MAILBOX_BYTES, &residency) == 0);
    CHECK(mincore((void *)view.deadline, HWT_MAILBOX_BYTES, &residency) < 0 && errno == ENOMEM);
    /* Only fixture code knows both calls were suppressed and can clean them
     * up. The receipt must continue to report unresolved ownership. */
    CHECK(__real_close(refused_fd) == 0 && __real_munmap(view.phase, HWT_MAILBOX_BYTES) == 0);
    CHECK(hwt_linux_root_mailbox_destroy(root) == EBUSY);
}
#endif

int main(void)
{
    read_and_seal_exact_objects();
    puts("PASS root-map-01 | exact read-only transfer and final seals preserve existing writable views");
    premature_and_failed_setup_are_terminal();
    puts("PASS root-map-02 | early offer, early seal and failed setup cannot be replayed");
    partial_sealing_cannot_rearm_or_hide_sibling();
    puts("PASS root-map-03 | seal failure retains separate sibling disposition");
#ifdef HWT_ROOT_MAILBOX_FAULT
    uncertain_release_keeps_actual_obligations();
    puts("PASS root-map-04 | refused release retains exact resources and closes the sibling");
#endif
    return 0;
}
