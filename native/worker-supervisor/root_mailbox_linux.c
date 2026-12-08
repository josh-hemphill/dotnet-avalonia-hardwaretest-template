#define _GNU_SOURCE
#include "root_mailbox_linux.h"

#if !defined(__linux__) || !defined(__x86_64__)
#error This mapping backend requires Linux x64.
#endif

#include <errno.h>
#include <fcntl.h>
#include <stdio.h>
#include <stdlib.h>
#include <sys/mman.h>
#include <sys/stat.h>
#include <unistd.h>

static const int extent_seals = F_SEAL_GROW | F_SEAL_SHRINK;
static const int final_seals = F_SEAL_GROW | F_SEAL_SHRINK | F_SEAL_FUTURE_WRITE | F_SEAL_SEAL;

struct root_object {
    int descriptor;
    void *address;
    bool mapped;
    struct hwt_linux_object_identity identity;
};
struct hwt_linux_root_mailbox {
    struct root_object deadline, phase;
    int deadline_read_only;
    struct hwt_linux_root_mailbox_facts facts;
    struct { bool mapping; uintptr_t resource; int error; } unknown[5];
};

struct hwt_linux_root_mailbox *hwt_linux_root_mailbox_prepare(void)
{
    struct hwt_linux_root_mailbox *owner = calloc(1, sizeof(*owner));
    if (owner != NULL)
        owner->deadline.descriptor = owner->phase.descriptor = owner->deadline_read_only = -1;
    return owner;
}

static int inspect(int descriptor, int access, int required_seals,
    struct hwt_linux_object_identity *identity)
{
    int seals = fcntl(descriptor, F_GET_SEALS);
    if (seals < 0) return errno;
    if ((seals & required_seals) != required_seals) return EACCES;
    struct stat value;
    if (fstat(descriptor, &value) != 0) return errno;
    if (!S_ISREG(value.st_mode) || value.st_size != HWT_MAILBOX_BYTES) return EINVAL;
    int status = fcntl(descriptor, F_GETFL);
    if (status < 0) return errno;
    if ((status & O_ACCMODE) != access) return EACCES;
    status = fcntl(descriptor, F_GETFD);
    if (status < 0) return errno;
    if (!(status & FD_CLOEXEC)) return EACCES;
    *identity = (struct hwt_linux_object_identity) { (uint64_t)value.st_dev, (uint64_t)value.st_ino };
    return 0;
}

static bool same_object(struct hwt_linux_object_identity first, struct hwt_linux_object_identity second)
{
    return first.device == second.device && first.inode == second.inode;
}

static int create_object(struct root_object *object, const char *name)
{
    object->descriptor = memfd_create(name, MFD_CLOEXEC | MFD_ALLOW_SEALING);
    if (object->descriptor < 0) return errno;
    int failure = posix_fallocate(object->descriptor, 0, HWT_MAILBOX_BYTES);
    if (failure != 0) return failure;
    if (fcntl(object->descriptor, F_ADD_SEALS, extent_seals) != 0) return errno;
    failure = inspect(object->descriptor, O_RDWR, extent_seals, &object->identity);
    if (failure != 0) return failure;
    void *address = mmap(NULL, HWT_MAILBOX_BYTES, PROT_READ | PROT_WRITE, MAP_SHARED,
        object->descriptor, 0);
    if (address == MAP_FAILED) return errno;
    object->address = address;
    object->mapped = true;
    return 0;
}

static int reopen_deadline(struct hwt_linux_root_mailbox *owner)
{
    char path[64];
    int length = snprintf(path, sizeof(path), "/proc/self/fd/%d", owner->deadline.descriptor);
    if (length < 0 || (size_t)length >= sizeof(path)) return EOVERFLOW;
    owner->deadline_read_only = open(path, O_RDONLY | O_CLOEXEC);
    if (owner->deadline_read_only < 0) return errno;
    struct hwt_linux_object_identity actual;
    int failure = inspect(owner->deadline_read_only, O_RDONLY, extent_seals, &actual);
    if (failure != 0) return failure;
    return same_object(actual, owner->deadline.identity) ? 0 : EINVAL;
}

int hwt_linux_root_mailbox_create(struct hwt_linux_root_mailbox *owner,
    const unsigned char startup_id[16], uint64_t frequency, int64_t startup_deadline)
{
    if (owner->facts.creation_claimed || owner->facts.offer_claimed || owner->facts.finalization_claimed)
        return EALREADY;
    owner->facts.creation_claimed = true;
    if (sysconf(_SC_PAGESIZE) != HWT_MAILBOX_BYTES) return owner->facts.setup_error = ENOTSUP;
    int failure = create_object(&owner->deadline, "hwt-deadline");
    if (failure == 0) failure = create_object(&owner->phase, "hwt-phase");
    if (failure == 0 && same_object(owner->deadline.identity, owner->phase.identity)) failure = EINVAL;
    if (failure == 0) failure = reopen_deadline(owner);
    if (failure != 0) return owner->facts.setup_error = failure;
    if (!hwt_mailbox_initialize(owner->deadline.address, owner->phase.address,
            startup_id, frequency, startup_deadline))
        return owner->facts.setup_error = EINVAL;
    owner->facts.ready = true;
    return 0;
}

struct hwt_linux_root_mailbox_facts hwt_linux_root_mailbox_snapshot(
    const struct hwt_linux_root_mailbox *owner)
{
    return owner->facts;
}

struct hwt_mailbox_view hwt_linux_root_mailbox_view(const struct hwt_linux_root_mailbox *owner)
{
    return owner->facts.ready
        ? (struct hwt_mailbox_view) { owner->deadline.address, owner->phase.address }
        : (struct hwt_mailbox_view) { NULL, NULL };
}

struct hwt_deadline_page *hwt_linux_root_mailbox_deadline(const struct hwt_linux_root_mailbox *owner)
{
    return owner->facts.ready ? owner->deadline.address : NULL;
}

int hwt_linux_root_mailbox_offer(struct hwt_linux_root_mailbox *owner,
    struct hwt_linux_mailbox_offer *offer)
{
    *offer = (struct hwt_linux_mailbox_offer) { .deadline_read_only = -1, .phase_read_write = -1 };
    if (owner->facts.offer_claimed || owner->facts.finalization_claimed) return EALREADY;
    owner->facts.offer_claimed = true;
    if (!owner->facts.ready) return ENOTCONN;
    *offer = (struct hwt_linux_mailbox_offer) {
        owner->deadline_read_only, owner->phase.descriptor, owner->deadline.identity, owner->phase.identity
    };
    return 0;
}

static int seal(const struct root_object *object)
{
    if (fcntl(object->descriptor, F_ADD_SEALS, final_seals) != 0) return errno;
    struct hwt_linux_object_identity actual;
    int failure = inspect(object->descriptor, O_RDWR, final_seals, &actual);
    if (failure != 0) return failure;
    return same_object(actual, object->identity) ? 0 : EINVAL;
}

int hwt_linux_root_mailbox_finalize(struct hwt_linux_root_mailbox *owner)
{
    if (owner->facts.finalization_claimed) return EALREADY;
    owner->facts.finalization_claimed = true;
    if (!owner->facts.ready || !owner->facts.offer_claimed) return ENOTCONN;
    owner->facts.deadline_seal_error = seal(&owner->deadline);
    owner->facts.phase_seal_error = seal(&owner->phase);
    int failure = owner->facts.deadline_seal_error != 0
        ? owner->facts.deadline_seal_error : owner->facts.phase_seal_error;
    owner->facts.final_seals_verified = failure == 0;
    return failure;
}

static void remember(struct hwt_linux_root_mailbox *owner, bool mapping, uintptr_t resource, int error)
{
    unsigned index = owner->facts.unknown_resources++;
    owner->unknown[index].mapping = mapping;
    owner->unknown[index].resource = resource;
    owner->unknown[index].error = error;
}

static void unmap_object(struct hwt_linux_root_mailbox *owner, struct root_object *object)
{
    if (!object->mapped) return;
    void *address = object->address;
    object->mapped = false;
    object->address = NULL;
    if (munmap(address, HWT_MAILBOX_BYTES) != 0) {
        int failure = errno;
        if (owner->facts.unmap_error == 0) owner->facts.unmap_error = failure;
        remember(owner, true, (uintptr_t)address, failure);
    }
}

static void close_descriptor(struct hwt_linux_root_mailbox *owner, int *slot)
{
    int descriptor = *slot;
    *slot = -1;
    if (descriptor >= 0 && close(descriptor) != 0) {
        int failure = errno;
        if (owner->facts.close_error == 0) owner->facts.close_error = failure;
        remember(owner, false, (uintptr_t)descriptor, failure);
    }
}

int hwt_linux_root_mailbox_close(struct hwt_linux_root_mailbox *owner)
{
    owner->facts.creation_claimed = true;
    owner->facts.ready = false;
    unmap_object(owner, &owner->phase);
    unmap_object(owner, &owner->deadline);
    close_descriptor(owner, &owner->deadline_read_only);
    close_descriptor(owner, &owner->phase.descriptor);
    close_descriptor(owner, &owner->deadline.descriptor);
    owner->facts.released = owner->facts.unknown_resources == 0;
    return owner->facts.unmap_error != 0 ? owner->facts.unmap_error : owner->facts.close_error;
}

int hwt_linux_root_mailbox_destroy(struct hwt_linux_root_mailbox *owner)
{
    if (!owner->facts.released) return EBUSY;
    free(owner);
    return 0;
}
