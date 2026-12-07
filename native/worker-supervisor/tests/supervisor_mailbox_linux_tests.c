#define _GNU_SOURCE
#include "../supervisor_mailbox.h"
#include <errno.h>
#include <fcntl.h>
#include <linux/memfd.h>
#include <stdio.h>
#include <stdlib.h>
#include <sys/mman.h>
#include <sys/stat.h>
#include <sys/syscall.h>
#include <unistd.h>

#define CHECK(value) do { if (!(value)) { \
    fprintf(stderr, "%s:%d: %s (errno=%d)\n", __FILE__, __LINE__, #value, errno); exit(1); } } while (0)

static void mutation_denied(int descriptor)
{
    unsigned char byte = 0;
    errno = 0; CHECK(pwrite(descriptor, &byte, 1, 0) == -1 && errno == EPERM);
    errno = 0; CHECK(ftruncate(descriptor, HWT_MAILBOX_BYTES - 1) == -1 && errno == EPERM);
    errno = 0; CHECK(ftruncate(descriptor, HWT_MAILBOX_BYTES + 1) == -1 && errno == EPERM);
    errno = 0;
    void *new_write = mmap(NULL, HWT_MAILBOX_BYTES, PROT_READ | PROT_WRITE, MAP_SHARED, descriptor, 0);
    CHECK(new_write == MAP_FAILED && errno == EPERM);
}

void hwt_mailbox_platform_tests(void)
{
    int deadline_fd = (int)syscall(SYS_memfd_create, "hwt-deadline-fixture", MFD_CLOEXEC | MFD_ALLOW_SEALING);
    int phase_fd = (int)syscall(SYS_memfd_create, "hwt-phase-fixture", MFD_CLOEXEC | MFD_ALLOW_SEALING);
    CHECK(deadline_fd >= 0 && phase_fd >= 0);
    CHECK(ftruncate(deadline_fd, HWT_MAILBOX_BYTES) == 0 && ftruncate(phase_fd, HWT_MAILBOX_BYTES) == 0);
    struct hwt_deadline_page *root_deadline = mmap(NULL, HWT_MAILBOX_BYTES, PROT_READ | PROT_WRITE, MAP_SHARED, deadline_fd, 0);
    struct hwt_phase_page *root_phase = mmap(NULL, HWT_MAILBOX_BYTES, PROT_READ | PROT_WRITE, MAP_SHARED, phase_fd, 0);
    CHECK(root_deadline != MAP_FAILED && root_phase != MAP_FAILED);
    unsigned char identity[16] = { 42 };
    CHECK(hwt_mailbox_initialize(root_deadline, root_phase, identity, 1000000000, 500));
    char name[64]; CHECK(snprintf(name, sizeof(name), "/proc/self/fd/%d", deadline_fd) > 0);
    /* dup/F_DUPFD would retain O_RDWR. This is a genuine read-only open file
     * description of the same anonymous object, verified before use. */
    int deadline_read_only = open(name, O_RDONLY | O_CLOEXEC); CHECK(deadline_read_only >= 0);
    CHECK((fcntl(deadline_read_only, F_GETFL) & O_ACCMODE) == O_RDONLY);
    struct stat original, received;
    CHECK(fstat(deadline_fd, &original) == 0 && fstat(deadline_read_only, &received) == 0);
    CHECK(original.st_dev == received.st_dev && original.st_ino == received.st_ino && received.st_size == HWT_MAILBOX_BYTES);
    const struct hwt_deadline_page *native_deadline = mmap(NULL, HWT_MAILBOX_BYTES, PROT_READ, MAP_SHARED, deadline_read_only, 0);
    struct hwt_phase_page *native_phase = mmap(NULL, HWT_MAILBOX_BYTES, PROT_READ | PROT_WRITE, MAP_SHARED, phase_fd, 0);
    CHECK(native_deadline != MAP_FAILED && native_phase != MAP_FAILED);
    const int required = F_SEAL_GROW | F_SEAL_SHRINK | F_SEAL_FUTURE_WRITE | F_SEAL_SEAL;
    CHECK(fcntl(deadline_fd, F_ADD_SEALS, required) == 0 && fcntl(phase_fd, F_ADD_SEALS, required) == 0);
    CHECK((fcntl(deadline_read_only, F_GET_SEALS) & required) == required);
    CHECK((fcntl(phase_fd, F_GET_SEALS) & required) == required);
    mutation_denied(deadline_fd); mutation_denied(phase_fd);
    /* Reopening an ordinary same-user path to the actual object does not
     * recover write/truncate/map authority after final seals. */
    int reopened = open(name, O_RDWR | O_CLOEXEC); CHECK(reopened >= 0);
    mutation_denied(reopened); CHECK(close(reopened) == 0);
    struct hwt_mailbox_view native = { native_deadline, native_phase };
    struct hwt_mailbox_view root = { root_deadline, root_phase };
    CHECK(hwt_mailbox_validate(native, identity, 1000000000, 500));
    CHECK(hwt_mailbox_commit(native, HWT_PHASE_ACTOR_NATIVE, HWT_PHASE_NATIVE_EXACT_EXIT).phase == HWT_PHASE_NATIVE_EXACT_EXIT);
    CHECK(hwt_mailbox_read(root).phase == HWT_PHASE_NATIVE_EXACT_EXIT);
    CHECK(hwt_mailbox_root_retire(root_deadline, 700, true));
    CHECK(hwt_mailbox_read(native).earliest_retirement == 700 && hwt_mailbox_read(native).ordinary_cut);
    CHECK(hwt_mailbox_root_retire(root_deadline, 600, false));
    CHECK(hwt_mailbox_read(native).earliest_retirement == 600 && hwt_mailbox_read(native).ordinary_cut);
    /* Private COW remains harmless: it cannot change the actual shared cause. */
    struct hwt_phase_page *private_copy = mmap(NULL, HWT_MAILBOX_BYTES, PROT_READ | PROT_WRITE, MAP_PRIVATE, phase_fd, 0);
    CHECK(private_copy != MAP_FAILED);
    private_copy->phase = HWT_PHASE_READY;
    CHECK(hwt_mailbox_read(native).phase == HWT_PHASE_NATIVE_EXACT_EXIT);
    CHECK(munmap(private_copy, HWT_MAILBOX_BYTES) == 0);
    CHECK(munmap(native_phase, HWT_MAILBOX_BYTES) == 0 && munmap((void *)native_deadline, HWT_MAILBOX_BYTES) == 0);
    CHECK(munmap(root_phase, HWT_MAILBOX_BYTES) == 0 && munmap(root_deadline, HWT_MAILBOX_BYTES) == 0);
    CHECK(close(deadline_read_only) == 0 && close(phase_fd) == 0 && close(deadline_fd) == 0);
}
