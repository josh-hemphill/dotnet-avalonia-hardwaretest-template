#define _GNU_SOURCE
#include "../mailbox_linux.h"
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
#include <sys/stat.h>
#include <sys/syscall.h>
#include <unistd.h>

#define CHECK(value) do { if (!(value)) { \
    fprintf(stderr, "%s:%d: %s (errno=%d)\n", __FILE__, __LINE__, #value, errno); exit(1); } } while (0)
static const unsigned char identity[16] = { 42 };
static const int final_seals = F_SEAL_GROW | F_SEAL_SHRINK | F_SEAL_FUTURE_WRITE | F_SEAL_SEAL;
#ifdef HWT_MAP_ORDER_TEST
static struct { int descriptor, writer; bool armed, fired; unsigned calls; } order_probe;
extern int __real_fstat(int descriptor, struct stat *value);
int __wrap_fstat(int descriptor, struct stat *value)
{
    int result = __real_fstat(descriptor, value);
    if (order_probe.armed && descriptor == order_probe.descriptor && result == 0) {
        ++order_probe.calls;
        if (!order_probe.fired) {
            CHECK(value->st_size == HWT_MAILBOX_BYTES);
            CHECK(ftruncate(order_probe.writer, 0) == 0);
            CHECK(fcntl(order_probe.writer, F_ADD_SEALS, F_SEAL_GROW | F_SEAL_SHRINK) == 0);
            order_probe.fired = true;
        }
    }
    return result;
}
#endif
struct root {
    int deadline, phase, read_only;
    struct hwt_deadline_page *deadline_view;
    struct hwt_phase_page *phase_view;
    struct hwt_linux_object_identity deadline_identity, phase_identity;
};
static struct hwt_linux_object_identity fingerprint(int descriptor)
{
    struct stat value; CHECK(fstat(descriptor, &value) == 0);
    return (struct hwt_linux_object_identity) { (uint64_t)value.st_dev, (uint64_t)value.st_ino };
}
static int readonly(int descriptor)
{
    char path[64]; CHECK(snprintf(path, sizeof(path), "/proc/self/fd/%d", descriptor) > 0);
    int result = open(path, O_RDONLY | O_CLOEXEC); CHECK(result >= 0); return result;
}
static int duplicate(int descriptor)
{ int result = fcntl(descriptor, F_DUPFD_CLOEXEC, 3); CHECK(result >= 0); return result; }
static struct root prepare(bool extent_seals)
{
    struct root root;
    root.deadline = (int)syscall(SYS_memfd_create, "hwt-owned-deadline", MFD_CLOEXEC | MFD_ALLOW_SEALING);
    root.phase = (int)syscall(SYS_memfd_create, "hwt-owned-phase", MFD_CLOEXEC | MFD_ALLOW_SEALING);
    CHECK(root.deadline >= 0 && root.phase >= 0);
    CHECK(ftruncate(root.deadline, HWT_MAILBOX_BYTES) == 0 && ftruncate(root.phase, HWT_MAILBOX_BYTES) == 0);
    root.deadline_view = mmap(NULL, HWT_MAILBOX_BYTES, PROT_READ | PROT_WRITE, MAP_SHARED, root.deadline, 0);
    root.phase_view = mmap(NULL, HWT_MAILBOX_BYTES, PROT_READ | PROT_WRITE, MAP_SHARED, root.phase, 0);
    CHECK(root.deadline_view != MAP_FAILED && root.phase_view != MAP_FAILED);
    CHECK(hwt_mailbox_initialize(root.deadline_view, root.phase_view, identity, 1000000000, 500));
    if (extent_seals) {
        CHECK(fcntl(root.deadline, F_ADD_SEALS, F_SEAL_GROW | F_SEAL_SHRINK) == 0);
        CHECK(fcntl(root.phase, F_ADD_SEALS, F_SEAL_GROW | F_SEAL_SHRINK) == 0);
    }
    root.read_only = readonly(root.deadline);
    root.deadline_identity = fingerprint(root.deadline); root.phase_identity = fingerprint(root.phase);
    return root;
}
static void final_seal(struct root *root)
{ CHECK(fcntl(root->deadline, F_ADD_SEALS, final_seals) == 0 && fcntl(root->phase, F_ADD_SEALS, final_seals) == 0); }
static void close_root(struct root *root)
{
    CHECK(munmap(root->phase_view, HWT_MAILBOX_BYTES) == 0 && munmap(root->deadline_view, HWT_MAILBOX_BYTES) == 0);
    CHECK(close(root->read_only) == 0 && close(root->phase) == 0 && close(root->deadline) == 0);
}
static int take(struct hwt_linux_mailbox *owner, struct root *root, int *deadline, int *phase)
{ return hwt_linux_mailbox_take(owner, deadline, phase, root->deadline_identity, root->phase_identity, identity, 1000000000, 500); }
static struct hwt_linux_mailbox *bound(struct root *root)
{
    struct hwt_linux_mailbox *owner = hwt_linux_mailbox_prepare(); CHECK(owner != NULL);
    int deadline = duplicate(root->read_only), phase = duplicate(root->phase);
    CHECK(take(owner, root, &deadline, &phase) == 0 && deadline == -1 && phase == -1);
    CHECK(hwt_linux_mailbox_snapshot(owner).header_valid);
    return owner;
}
static void close_owner(struct hwt_linux_mailbox *owner)
{
    CHECK(hwt_linux_mailbox_close(owner) == 0 && hwt_linux_mailbox_snapshot(owner).released);
    struct hwt_mailbox_view view = hwt_linux_mailbox_view(owner);
    CHECK(view.deadline == NULL && view.phase == NULL);
    CHECK(hwt_linux_mailbox_close(owner) == 0);
    CHECK(hwt_linux_mailbox_destroy(owner) == 0);
}
static void unused_and_one_use(void)
{
    struct hwt_linux_mailbox *owner = hwt_linux_mailbox_prepare(); CHECK(owner != NULL);
    CHECK(hwt_linux_mailbox_destroy(owner) == EBUSY);
    CHECK(hwt_linux_mailbox_view(owner).deadline == NULL);
    CHECK(hwt_linux_mailbox_verify_seals(owner) == ENOTCONN);
    CHECK(hwt_linux_mailbox_verify_seals(owner) == EALREADY);
    close_owner(owner);
}
static void valid_views_and_seals(void)
{
    struct root root = prepare(true);
    struct hwt_linux_mailbox *owner = bound(&root);
    struct hwt_mailbox_view native = hwt_linux_mailbox_view(owner);
    CHECK(hwt_mailbox_read(native).phase == HWT_PHASE_PENDING);
    CHECK(!hwt_linux_mailbox_snapshot(owner).final_seals_verified);
    final_seal(&root);
    CHECK(hwt_linux_mailbox_verify_seals(owner) == 0 && hwt_linux_mailbox_snapshot(owner).final_seals_verified);
    CHECK(hwt_linux_mailbox_verify_seals(owner) == EALREADY);
    CHECK(hwt_mailbox_commit(native, HWT_PHASE_ACTOR_NATIVE, HWT_PHASE_NATIVE_EXACT_EXIT).won);
    CHECK(root.phase_view->phase == HWT_PHASE_NATIVE_EXACT_EXIT);
    CHECK(hwt_mailbox_root_retire(root.deadline_view, 700, true));
    CHECK(hwt_mailbox_read(native).ordinary_cut && hwt_mailbox_read(native).earliest_retirement == 700);
    close_owner(owner); close_root(&root);
}
static void substituted_object_is_not_accepted(void)
{
    struct root original = prepare(true), substituted = prepare(true);
    struct hwt_linux_mailbox *owner = hwt_linux_mailbox_prepare(); CHECK(owner != NULL);
    int deadline = duplicate(substituted.read_only), phase = duplicate(original.phase);
    CHECK(take(owner, &original, &deadline, &phase) == EINVAL && deadline == -1 && phase == -1);
    CHECK(hwt_linux_mailbox_snapshot(owner).descriptors_taken && !hwt_linux_mailbox_snapshot(owner).header_valid);
    CHECK(take(owner, &original, &deadline, &phase) == EALREADY);
    close_owner(owner); close_root(&substituted); close_root(&original);
}
static void access_and_cloexec_are_not_inferred(void)
{
    struct root root = prepare(true);
    for (unsigned mode = 0; mode < 3; ++mode) {
        struct hwt_linux_mailbox *owner = hwt_linux_mailbox_prepare(); CHECK(owner != NULL);
        int deadline = duplicate(mode == 0 ? root.deadline : root.read_only);
        int phase = mode == 1 ? readonly(root.phase) : duplicate(root.phase);
        if (mode == 2) CHECK(fcntl(phase, F_SETFD, 0) == 0);
        CHECK(take(owner, &root, &deadline, &phase) == EACCES);
        CHECK(deadline == -1 && phase == -1 && !hwt_linux_mailbox_snapshot(owner).header_valid);
        close_owner(owner);
    }
    close_root(&root);
}
static void extent_guards_precede_mapping(void)
{
    struct root root = prepare(false);
    struct hwt_linux_mailbox *owner = hwt_linux_mailbox_prepare(); CHECK(owner != NULL);
    int deadline = duplicate(root.read_only), phase = duplicate(root.phase);
    CHECK(take(owner, &root, &deadline, &phase) == EACCES);
    CHECK(hwt_linux_mailbox_view(owner).phase == NULL);
    close_owner(owner); close_root(&root);
}
static void final_seals_cannot_precede_native_phase_map(void)
{
    struct root root = prepare(true); final_seal(&root);
    struct hwt_linux_mailbox *owner = hwt_linux_mailbox_prepare(); CHECK(owner != NULL);
    int deadline = duplicate(root.read_only), phase = duplicate(root.phase);
    CHECK(take(owner, &root, &deadline, &phase) != 0);
    CHECK(!hwt_linux_mailbox_snapshot(owner).header_valid);
    close_owner(owner); close_root(&root);
}
static void early_seal_verification_cannot_rearm(void)
{
    struct root root = prepare(true);
    struct hwt_linux_mailbox *owner = bound(&root);
    CHECK(hwt_linux_mailbox_verify_seals(owner) == EACCES);
    final_seal(&root);
    CHECK(hwt_linux_mailbox_verify_seals(owner) == EALREADY);
    CHECK(!hwt_linux_mailbox_snapshot(owner).final_seals_verified && hwt_linux_mailbox_snapshot(owner).seal_error == EACCES);
    close_owner(owner); close_root(&root);
}
static void duplicate_descriptor_is_closed_once(void)
{
    struct root root = prepare(true);
    struct hwt_linux_mailbox *owner = hwt_linux_mailbox_prepare(); CHECK(owner != NULL);
    int deadline = duplicate(root.read_only), phase = deadline, original_number = deadline;
    CHECK(take(owner, &root, &deadline, &phase) == EINVAL && deadline == -1 && phase == -1);
    CHECK(hwt_linux_mailbox_close(owner) == 0);
    int unrelated = open("/dev/null", O_RDONLY | O_CLOEXEC); CHECK(unrelated == original_number);
    CHECK(hwt_linux_mailbox_close(owner) == 0 && fcntl(unrelated, F_GETFD) >= 0);
    CHECK(hwt_linux_mailbox_destroy(owner) == 0 && close(unrelated) == 0);
    close_root(&root);
}
static void malformed_objects_and_header_are_refused(void)
{
    for (unsigned mode = 0; mode < 3; ++mode) {
        struct root root = prepare(mode != 1);
        struct hwt_linux_mailbox *owner = hwt_linux_mailbox_prepare(); CHECK(owner != NULL);
        if (mode == 0) root.phase_view->header.startup_id[15] ^= 1;
        if (mode == 1) {
            CHECK(ftruncate(root.deadline, HWT_MAILBOX_BYTES * 2) == 0);
            CHECK(fcntl(root.deadline, F_ADD_SEALS, F_SEAL_GROW | F_SEAL_SHRINK) == 0);
            CHECK(fcntl(root.phase, F_ADD_SEALS, F_SEAL_GROW | F_SEAL_SHRINK) == 0);
        }
        int deadline, pipe_write = -1;
        if (mode == 2) {
            int descriptors[2]; CHECK(pipe2(descriptors, O_CLOEXEC) == 0);
            deadline = descriptors[0]; pipe_write = descriptors[1];
        } else deadline = duplicate(root.read_only);
        int phase = duplicate(root.phase);
        CHECK(take(owner, &root, &deadline, &phase) == EINVAL);
        CHECK(deadline == -1 && phase == -1 && !hwt_linux_mailbox_snapshot(owner).header_valid);
        close_owner(owner);
        if (pipe_write >= 0) CHECK(close(pipe_write) == 0);
        close_root(&root);
    }
}
#ifdef HWT_MAP_ORDER_TEST
static void immutable_extent_is_observed_before_size(void)
{
    struct root root = prepare(false);
    CHECK(fcntl(root.phase, F_ADD_SEALS, F_SEAL_GROW | F_SEAL_SHRINK) == 0);
    struct hwt_linux_mailbox *owner = hwt_linux_mailbox_prepare(); CHECK(owner != NULL);
    int deadline = duplicate(root.read_only), phase = duplicate(root.phase);
    order_probe.descriptor = deadline; order_probe.writer = root.deadline; order_probe.armed = true;
    int failure = take(owner, &root, &deadline, &phase);
    order_probe.armed = false;
    CHECK(failure == EACCES && !hwt_linux_mailbox_snapshot(owner).header_valid);
    CHECK(order_probe.calls == 0 && !order_probe.fired);
    CHECK(hwt_linux_mailbox_view(owner).deadline == NULL);
    printf("PROBE extent-order fstatCalls=%u resizeAndSeal=%u\n", order_probe.calls, order_probe.fired ? 1U : 0U);
    close_owner(owner); close_root(&root);
}
#endif

static void deny_release(int number, uintptr_t target, int error)
{
    struct sock_filter instructions[] = {
        BPF_STMT(BPF_LD | BPF_W | BPF_ABS, offsetof(struct seccomp_data, arch)),
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, AUDIT_ARCH_X86_64, 1, 0),
        BPF_STMT(BPF_RET | BPF_K, SECCOMP_RET_KILL_PROCESS),
        BPF_STMT(BPF_LD | BPF_W | BPF_ABS, offsetof(struct seccomp_data, nr)),
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, (unsigned)number, 0, 5),
        BPF_STMT(BPF_LD | BPF_W | BPF_ABS, offsetof(struct seccomp_data, args[0])),
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, (uint32_t)target, 0, 3),
        BPF_STMT(BPF_LD | BPF_W | BPF_ABS, offsetof(struct seccomp_data, args[0]) + 4),
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, (uint32_t)(target >> 32), 0, 1),
        BPF_STMT(BPF_RET | BPF_K, SECCOMP_RET_ERRNO | (unsigned)error),
        BPF_STMT(BPF_RET | BPF_K, SECCOMP_RET_ALLOW)
    };
    struct sock_fprog program = { (unsigned short)(sizeof(instructions) / sizeof(instructions[0])), instructions };
    CHECK(prctl(PR_SET_NO_NEW_PRIVS, 1UL, 0UL, 0UL, 0UL) == 0);
    CHECK(prctl(PR_SET_SECCOMP, (unsigned long)SECCOMP_MODE_FILTER, (unsigned long)(uintptr_t)&program, 0UL, 0UL) == 0);
}
static void denied_close_is_retained(void)
{
    struct root root = prepare(true);
    struct hwt_linux_mailbox *owner = hwt_linux_mailbox_prepare(); CHECK(owner != NULL);
    int deadline = duplicate(root.read_only), phase = duplicate(root.phase), target = deadline;
    CHECK(take(owner, &root, &deadline, &phase) == 0);
    final_seal(&root); CHECK(hwt_linux_mailbox_verify_seals(owner) == 0);
    deny_release(SYS_close, (uintptr_t)target, EINTR);
    CHECK(hwt_linux_mailbox_close(owner) == EINTR);
    CHECK(fcntl(target, F_GETFD) >= 0);
    struct hwt_linux_mailbox_facts facts = hwt_linux_mailbox_snapshot(owner);
    CHECK(!facts.released && facts.unknown_resources == 1 && facts.close_error == EINTR);
    CHECK(hwt_linux_mailbox_close(owner) == EINTR && hwt_linux_mailbox_snapshot(owner).unknown_resources == 1);
    CHECK(hwt_linux_mailbox_destroy(owner) == EBUSY);
    close_root(&root); /* The dedicated native process exits with the unknown FD. */
}
static void denied_unmap_is_retained(void)
{
    struct root root = prepare(true);
    struct hwt_linux_mailbox *owner = bound(&root);
    final_seal(&root); CHECK(hwt_linux_mailbox_verify_seals(owner) == 0);
    const void *address = hwt_linux_mailbox_view(owner).deadline;
    deny_release(SYS_munmap, (uintptr_t)address, EPERM);
    CHECK(hwt_linux_mailbox_close(owner) == EPERM);
    unsigned char resident;
    CHECK(mincore((void *)address, HWT_MAILBOX_BYTES, &resident) == 0);
    struct hwt_linux_mailbox_facts facts = hwt_linux_mailbox_snapshot(owner);
    CHECK(!facts.released && facts.unknown_resources == 1 && facts.unmap_error == EPERM);
    CHECK(hwt_linux_mailbox_close(owner) == EPERM && hwt_linux_mailbox_snapshot(owner).unknown_resources == 1);
    CHECK(hwt_linux_mailbox_destroy(owner) == EBUSY);
    close_root(&root); /* The dedicated native process exits with the unknown map. */
}
int main(int argc, char **argv)
{
    CHECK(pthread_setcancelstate(PTHREAD_CANCEL_DISABLE, NULL) == 0);
    struct rlimit no_core = { 0, 0 }; CHECK(setrlimit(RLIMIT_CORE, &no_core) == 0);
#ifdef HWT_MAP_ORDER_TEST
    if (argc == 2 && strcmp(argv[1], "--extent-order") == 0) {
        immutable_extent_is_observed_before_size(); puts("PASS map-owner-12"); return 0;
    }
#endif
    if (argc == 2 && strcmp(argv[1], "--close-deny") == 0) {
        denied_close_is_retained(); puts("PASS map-owner-09"); return 0;
    }
    if (argc == 2 && strcmp(argv[1], "--unmap-deny") == 0) {
        denied_unmap_is_retained(); puts("PASS map-owner-10"); return 0;
    }
    CHECK(argc == 1);
    unused_and_one_use(); puts("PASS map-owner-01");
    valid_views_and_seals(); puts("PASS map-owner-02");
    substituted_object_is_not_accepted(); puts("PASS map-owner-03");
    access_and_cloexec_are_not_inferred(); puts("PASS map-owner-04");
    extent_guards_precede_mapping(); puts("PASS map-owner-05");
    final_seals_cannot_precede_native_phase_map(); puts("PASS map-owner-06");
    early_seal_verification_cannot_rearm(); puts("PASS map-owner-07");
    duplicate_descriptor_is_closed_once(); puts("PASS map-owner-08");
    malformed_objects_and_header_are_refused(); puts("PASS map-owner-11");
    return 0;
}
