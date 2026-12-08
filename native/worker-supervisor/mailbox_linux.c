#define _GNU_SOURCE
#include "mailbox_linux.h"
#if !defined(__linux__) || !defined(__x86_64__)
#error This mapping backend requires Linux x64.
#endif
#include <errno.h>
#include <fcntl.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/stat.h>
#include <unistd.h>

struct hwt_linux_mailbox {
    int deadline_fd, phase_fd;
    void *deadline_address, *phase_address;
    bool deadline_mapped, phase_mapped;
    struct hwt_linux_object_identity expected_deadline, expected_phase;
    struct hwt_linux_mailbox_facts facts;
    struct { bool mapping; uintptr_t value; int error; } unknown[4];
};
struct hwt_linux_mailbox *hwt_linux_mailbox_prepare(void)
{
    struct hwt_linux_mailbox *owner = calloc(1, sizeof(*owner));
    if (owner != NULL) owner->deadline_fd = owner->phase_fd = -1;
    return owner;
}
struct hwt_linux_mailbox_facts hwt_linux_mailbox_snapshot(const struct hwt_linux_mailbox *owner)
{ return owner->facts; }
struct hwt_mailbox_view hwt_linux_mailbox_view(const struct hwt_linux_mailbox *owner)
{
    return owner->facts.header_valid && !owner->facts.released
        ? (struct hwt_mailbox_view) { owner->deadline_address, owner->phase_address }
        : (struct hwt_mailbox_view) { NULL, NULL };
}
static int descriptor_valid(int descriptor, struct hwt_linux_object_identity expected, int access)
{
    /* Prove immutable extent FIRST. A prior size sample could become stale if
     * the object shrank and gained seals between fstat and F_GET_SEALS. */
    int seals = fcntl(descriptor, F_GET_SEALS);
    if (seals < 0) return errno;
    if ((seals & (F_SEAL_GROW | F_SEAL_SHRINK)) != (F_SEAL_GROW | F_SEAL_SHRINK)) return EACCES;
    struct stat actual;
    if (fstat(descriptor, &actual) != 0) return errno;
    if (!S_ISREG(actual.st_mode) || actual.st_size != HWT_MAILBOX_BYTES
        || (uint64_t)actual.st_dev != expected.device || (uint64_t)actual.st_ino != expected.inode) return EINVAL;
    int flags = fcntl(descriptor, F_GETFL);
    if (flags < 0) return errno;
    if ((flags & O_ACCMODE) != access) return EACCES;
    flags = fcntl(descriptor, F_GETFD);
    if (flags < 0) return errno;
    if (!(flags & FD_CLOEXEC)) return EACCES;
    return 0;
}
int hwt_linux_mailbox_take(struct hwt_linux_mailbox *owner, int *deadline_fd, int *phase_fd,
    struct hwt_linux_object_identity expected_deadline, struct hwt_linux_object_identity expected_phase,
    const unsigned char startup_id[16], uint64_t frequency, int64_t startup_deadline)
{
    if (owner->facts.adoption_claimed || owner->facts.verification_claimed) return EALREADY;
    owner->facts.adoption_claimed = true;
    if (deadline_fd == NULL || phase_fd == NULL || deadline_fd == phase_fd)
        return owner->facts.setup_error = EINVAL; /* Caller still owns those slots. */
    owner->deadline_fd = *deadline_fd; owner->phase_fd = *phase_fd;
    *deadline_fd = *phase_fd = -1;
    owner->facts.descriptors_taken = true;
    if (owner->deadline_fd == owner->phase_fd) {
        owner->phase_fd = -1; /* One unique actual descriptor, never close it twice. */
        return owner->facts.setup_error = EINVAL;
    }
    if (owner->deadline_fd < 0 || owner->phase_fd < 0
        || (expected_deadline.device == expected_phase.device && expected_deadline.inode == expected_phase.inode))
        return owner->facts.setup_error = EINVAL;
    owner->expected_deadline = expected_deadline; owner->expected_phase = expected_phase;
    int failure = descriptor_valid(owner->deadline_fd, expected_deadline, O_RDONLY);
    if (failure == 0) failure = descriptor_valid(owner->phase_fd, expected_phase, O_RDWR);
    if (failure != 0) return owner->facts.setup_error = failure;
    void *address = mmap(NULL, HWT_MAILBOX_BYTES, PROT_READ, MAP_SHARED, owner->deadline_fd, 0);
    if (address == MAP_FAILED) return owner->facts.setup_error = errno;
    owner->deadline_address = address; owner->deadline_mapped = true;
    address = mmap(NULL, HWT_MAILBOX_BYTES, PROT_READ | PROT_WRITE, MAP_SHARED, owner->phase_fd, 0);
    if (address == MAP_FAILED) return owner->facts.setup_error = errno;
    owner->phase_address = address; owner->phase_mapped = true;
    struct hwt_mailbox_view view = { owner->deadline_address, owner->phase_address };
    if (!hwt_mailbox_validate(view, startup_id, frequency, startup_deadline)) return owner->facts.setup_error = EINVAL;
    owner->facts.header_valid = true;
    return 0;
}
int hwt_linux_mailbox_verify_seals(struct hwt_linux_mailbox *owner)
{
    if (owner->facts.verification_claimed) return EALREADY;
    owner->facts.verification_claimed = true;
    if (!owner->facts.header_valid || owner->facts.released) return owner->facts.seal_error = ENOTCONN;
    int failure = descriptor_valid(owner->deadline_fd, owner->expected_deadline, O_RDONLY);
    if (failure == 0) failure = descriptor_valid(owner->phase_fd, owner->expected_phase, O_RDWR);
    if (failure != 0) return owner->facts.seal_error = failure;
    const int required = F_SEAL_GROW | F_SEAL_SHRINK | F_SEAL_FUTURE_WRITE | F_SEAL_SEAL;
    int deadline_seals = fcntl(owner->deadline_fd, F_GET_SEALS);
    if (deadline_seals < 0) return owner->facts.seal_error = errno;
    int phase_seals = fcntl(owner->phase_fd, F_GET_SEALS);
    if (phase_seals < 0) return owner->facts.seal_error = errno;
    if ((deadline_seals & required) != required || (phase_seals & required) != required)
        return owner->facts.seal_error = EACCES;
    owner->facts.final_seals_verified = true;
    return 0;
}
static void unknown(struct hwt_linux_mailbox *owner, bool mapping, uintptr_t value, int error)
{
    unsigned index = owner->facts.unknown_resources++;
    if (index < sizeof(owner->unknown) / sizeof(owner->unknown[0])) {
        owner->unknown[index].mapping = mapping; owner->unknown[index].value = value; owner->unknown[index].error = error;
    }
}
static void unmap_one(struct hwt_linux_mailbox *owner, void **slot, bool *mapped)
{
    if (!*mapped) return;
    void *address = *slot; *slot = NULL; *mapped = false;
    if (munmap(address, HWT_MAILBOX_BYTES) != 0) {
        int error = errno;
        if (owner->facts.unmap_error == 0) owner->facts.unmap_error = error;
        unknown(owner, true, (uintptr_t)address, error);
    }
}
static void close_one(struct hwt_linux_mailbox *owner, int *slot)
{
    int descriptor = *slot; *slot = -1;
    if (descriptor >= 0 && close(descriptor) != 0) {
        int error = errno;
        if (owner->facts.close_error == 0) owner->facts.close_error = error;
        unknown(owner, false, (uintptr_t)descriptor, error);
    }
}
int hwt_linux_mailbox_close(struct hwt_linux_mailbox *owner)
{
    owner->facts.adoption_claimed = true;
    owner->facts.header_valid = false;
    unmap_one(owner, &owner->phase_address, &owner->phase_mapped);
    unmap_one(owner, &owner->deadline_address, &owner->deadline_mapped);
    close_one(owner, &owner->phase_fd); close_one(owner, &owner->deadline_fd);
    owner->facts.released = owner->facts.unknown_resources == 0;
    return owner->facts.unmap_error != 0 ? owner->facts.unmap_error : owner->facts.close_error;
}
int hwt_linux_mailbox_destroy(struct hwt_linux_mailbox *owner)
{
    if (!owner->facts.released || owner->facts.unknown_resources != 0
        || owner->deadline_fd >= 0 || owner->phase_fd >= 0 || owner->deadline_mapped || owner->phase_mapped) return EBUSY;
    free(owner); return 0;
}
