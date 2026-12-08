#define _GNU_SOURCE
#include "../worker_child.h"
#include <errno.h>
#include <fcntl.h>
#include <linux/audit.h>
#include <linux/filter.h>
#include <linux/seccomp.h>
#include <poll.h>
#include <pthread.h>
#include <stdatomic.h>
#include <stddef.h>
#include <signal.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/resource.h>
#include <sys/prctl.h>
#include <sys/stat.h>
#include <sys/syscall.h>
#include <sys/wait.h>
#include <time.h>
#include <unistd.h>

extern char **environ;
static char executable[4096];

#define CHECK(expression) do { if (!(expression)) { \
    fprintf(stderr, "%s:%d: %s (errno=%d)\n", __FILE__, __LINE__, #expression, errno); exit(1); } } while (0)

static int64_t now_ms(void)
{
    struct timespec value;
    CHECK(clock_gettime(CLOCK_MONOTONIC, &value) == 0);
    return (int64_t)value.tv_sec * 1000 + value.tv_nsec / 1000000;
}
static void read_exact(int descriptor, void *target, size_t length)
{
    size_t offset = 0;
    int64_t deadline = now_ms() + 5000;
    while (offset < length) {
        CHECK(now_ms() < deadline);
        struct pollfd item = { .fd = descriptor, .events = POLLIN };
        int ready = poll(&item, 1, 20);
        if (ready < 0 && errno == EINTR) continue;
        CHECK(ready >= 0);
        if (ready == 0) continue;
        ssize_t count = read(descriptor, (unsigned char *)target + offset, length - offset);
        if (count < 0 && errno == EINTR) continue;
        CHECK(count > 0); offset += (size_t)count;
    }
}
static void exited(struct hwt_child *child)
{
    int64_t deadline = now_ms() + 5000;
    while (hwt_child_poll_exit(child) == HWT_EXIT_PENDING) {
        CHECK(now_ms() < deadline);
        struct timespec pause = { .tv_nsec = 1000000 };
        (void)nanosleep(&pause, NULL);
    }
    CHECK(hwt_child_poll_exit(child) == HWT_EXIT_CONFIRMED);
    int result;
    do { result = hwt_child_reap(child); } while (result == EINTR || result == EAGAIN);
    CHECK(result == 0); CHECK(hwt_child_snapshot(child).reaped);
}
static void streams_eof(struct hwt_child *child)
{
    unsigned char bytes[256];
    int descriptors[] = { hwt_child_stream(child, HWT_STREAM_OUTPUT), hwt_child_stream(child, HWT_STREAM_ERROR) };
    for (unsigned i = 0; i < sizeof(descriptors) / sizeof(descriptors[0]); ++i) {
        int64_t deadline = now_ms() + 5000;
        while (true) {
            CHECK(now_ms() < deadline);
            struct pollfd item = { .fd = descriptors[i], .events = POLLIN };
            int ready = poll(&item, 1, 20);
            if (ready < 0 && errno == EINTR) continue;
            CHECK(ready >= 0);
            if (ready == 0) continue;
            ssize_t count = read(descriptors[i], bytes, sizeof(bytes));
            if (count < 0 && errno == EINTR) continue;
            CHECK(count >= 0);
            if (count == 0) break;
        }
    }
}
static struct hwt_child *launch_fixture(const char *mode, const char *extra)
{
    struct hwt_child *child = hwt_child_prepare(); CHECK(child != NULL);
    char *arguments[] = { executable, (char *)mode, (char *)extra, NULL };
    CHECK(hwt_child_launch(child, executable, arguments, environ, NULL) == 0);
    CHECK(hwt_child_snapshot(child).created); CHECK(hwt_child_snapshot(child).identity_retained);
    CHECK(hwt_child_snapshot(child).launch_error == 0); CHECK(hwt_child_snapshot(child).signal_restore_error == 0);
    return child;
}
static void ready(struct hwt_child *child)
{
    char marker[5]; read_exact(hwt_child_stream(child, HWT_STREAM_OUTPUT), marker, sizeof(marker));
    CHECK(memcmp(marker, "ready", 5) == 0);
}
static void close_child(struct hwt_child *child)
{
    exited(child); streams_eof(child);
    CHECK(hwt_child_close(child) == 0);
    CHECK(!hwt_child_snapshot(child).identity_retained && hwt_child_stream(child, HWT_STREAM_INPUT) == -1 && hwt_child_stream(child, HWT_STREAM_OUTPUT) == -1
        && hwt_child_stream(child, HWT_STREAM_ERROR) == -1);
}
static void empty_and_invalid(void)
{
    struct hwt_child *child = hwt_child_prepare(); CHECK(child != NULL);
    CHECK(hwt_child_close(child) == 0); CHECK(!hwt_child_snapshot(child).created);
    CHECK(hwt_child_terminate(child) == EINVAL);
    char *unused_arguments[] = { executable, NULL };
    CHECK(hwt_child_launch(child, executable, unused_arguments, environ, NULL) == EALREADY);
    CHECK(hwt_child_destroy(child) == 0);
    child = hwt_child_prepare(); CHECK(child != NULL);
    char *arguments[] = { "relative", NULL };
    CHECK(hwt_child_launch(child, "relative", arguments, environ, NULL) == EINVAL);
    CHECK(!hwt_child_snapshot(child).created && !hwt_child_snapshot(child).identity_retained && hwt_child_snapshot(child).launch_error == EINVAL);
    CHECK(hwt_child_launch(child, executable, arguments, environ, NULL) == EALREADY);
    CHECK(hwt_child_snapshot(child).launch_error == EINVAL);
    CHECK(hwt_child_close(child) == 0); CHECK(hwt_child_destroy(child) == 0);
}
static void graceful_and_binary(void)
{
    struct hwt_child *child = launch_fixture("--fixture", NULL); ready(child);
    struct hwt_exec_fact execution = hwt_child_read_exec_error(child);
    CHECK(execution.state == HWT_EXEC_EOF_NO_RECORD && execution.stage == HWT_EXEC_NO_RECORD && execution.error == 0);
    CHECK(hwt_child_poll_exit(child) == HWT_EXIT_PENDING);
    CHECK(hwt_child_close(child) == EBUSY); CHECK(hwt_child_snapshot(child).identity_retained);
    CHECK(write(hwt_child_stream(child, HWT_STREAM_INPUT), "E", 1) == 1);
    unsigned char expected[] = { 'd', 'o', 'n', 'e', 0, 255 }, actual[6];
    read_exact(hwt_child_stream(child, HWT_STREAM_OUTPUT), actual, sizeof(actual)); CHECK(memcmp(actual, expected, sizeof(actual)) == 0);
    exited(child); CHECK(hwt_child_snapshot(child).status_known && hwt_child_snapshot(child).status == 7);
    CHECK(hwt_child_snapshot(child).status_code == CLD_EXITED);
    close_child(child); CHECK(hwt_child_destroy(child) == 0);
}
static void exact_kill(void)
{
    struct hwt_child *child = launch_fixture("--fixture", NULL); ready(child);
    CHECK(hwt_child_terminate(child) == 0);
    /* A native call return alone has not published an exit fact. */
    CHECK(!hwt_child_snapshot(child).exit_observed);
    exited(child); CHECK(hwt_child_snapshot(child).status_known && hwt_child_snapshot(child).status == SIGKILL);
    CHECK(hwt_child_snapshot(child).status_code == CLD_KILLED);
    close_child(child); CHECK(hwt_child_destroy(child) == 0);
}
static void already_exited(void)
{
    struct hwt_child *child = launch_fixture("--exit", NULL);
    exited(child); CHECK(hwt_child_snapshot(child).status_known && hwt_child_snapshot(child).status == 23);
    CHECK(hwt_child_poll_exit(child) == HWT_EXIT_CONFIRMED);
    close_child(child); CHECK(hwt_child_destroy(child) == 0);
}
static void independent_exact_targets(void)
{
    struct hwt_child *first = launch_fixture("--fixture", NULL); ready(first);
    struct hwt_child *second = launch_fixture("--fixture", NULL); ready(second);
    CHECK(hwt_child_terminate(first) == 0); exited(first);
    CHECK(hwt_child_snapshot(first).status_known && hwt_child_snapshot(first).status == SIGKILL);
    CHECK(hwt_child_poll_exit(second) == HWT_EXIT_PENDING);
    CHECK(write(hwt_child_stream(second, HWT_STREAM_INPUT), "E", 1) == 1); exited(second);
    CHECK(hwt_child_snapshot(second).status_known && hwt_child_snapshot(second).status == 7);
    close_child(first); close_child(second);
    CHECK(hwt_child_destroy(first) == 0); CHECK(hwt_child_destroy(second) == 0);
}
static void exec_failure(void)
{
    char path[] = "/tmp/hwt-exec-error-XXXXXX";
    int script = mkstemp(path); CHECK(script >= 0);
    const char contents[] = "#!/no-such-hwt-interpreter\n";
    CHECK(write(script, contents, sizeof(contents) - 1) == (ssize_t)sizeof(contents) - 1);
    CHECK(fchmod(script, 0700) == 0); CHECK(close(script) == 0);
    struct hwt_child *child = hwt_child_prepare(); CHECK(child != NULL); char *arguments[] = { path, NULL };
    CHECK(hwt_child_read_exec_error(child).state == HWT_EXEC_UNBOUND);
    CHECK(hwt_child_close_input(child) == ENOTCONN);
    CHECK(hwt_child_launch(child, path, arguments, environ, NULL) == 0);
    CHECK(hwt_child_snapshot(child).created && hwt_child_snapshot(child).identity_retained); exited(child);
    struct hwt_exec_fact execution = hwt_child_read_exec_error(child);
    CHECK(execution.state == HWT_EXEC_REPORTED_CLOSED && execution.stage == HWT_EXEC_IMAGE && execution.error == ENOENT);
    CHECK(hwt_child_snapshot(child).status_known && hwt_child_snapshot(child).status == 127);
    close_child(child); CHECK(hwt_child_destroy(child) == 0); CHECK(unlink(path) == 0);
}
static void high_descriptor_whitelist(void)
{
    int file = open("/dev/null", O_RDONLY); CHECK(file >= 0);
    int high = fcntl(file, F_DUPFD, 4096); CHECK(high == 4096); CHECK(close(file) == 0);
    struct rlimit saved; CHECK(getrlimit(RLIMIT_NOFILE, &saved) == 0);
    struct rlimit lowered = saved; lowered.rlim_cur = 64; CHECK(setrlimit(RLIMIT_NOFILE, &lowered) == 0);
    struct hwt_child *child = launch_fixture("--fixture", "4096");
    CHECK(setrlimit(RLIMIT_NOFILE, &saved) == 0); ready(child);
    CHECK(write(hwt_child_stream(child, HWT_STREAM_INPUT), "E", 1) == 1); exited(child);
    CHECK(hwt_child_snapshot(child).status_known && hwt_child_snapshot(child).status == 7); close_child(child); CHECK(hwt_child_destroy(child) == 0); CHECK(close(high) == 0);
}
static void stdio_collision(bool constrained)
{
    int saved[3];
    for (int i = 0; i < 3; ++i) { saved[i] = fcntl(i, F_DUPFD_CLOEXEC, 64); CHECK(saved[i] >= 64); }
    struct rlimit previous; CHECK(getrlimit(RLIMIT_NOFILE, &previous) == 0);
    if (constrained) {
        struct rlimit limit = previous; limit.rlim_cur = 24; CHECK(setrlimit(RLIMIT_NOFILE, &limit) == 0);
    }
    for (int i = 0; i < 3; ++i) CHECK(close(i) == 0);
    struct hwt_child *child = launch_fixture("--fixture", NULL);
    for (int i = 0; i < 3; ++i) { CHECK(dup2(saved[i], i) == i); CHECK(close(saved[i]) == 0); }
    CHECK(setrlimit(RLIMIT_NOFILE, &previous) == 0);
    CHECK(hwt_child_stream(child, HWT_STREAM_INPUT) >= 16 && hwt_child_stream(child, HWT_STREAM_OUTPUT) >= 16 && hwt_child_stream(child, HWT_STREAM_ERROR) >= 16);
    ready(child); CHECK(write(hwt_child_stream(child, HWT_STREAM_INPUT), "E", 1) == 1); close_child(child);
    CHECK(hwt_child_snapshot(child).status_known && hwt_child_snapshot(child).status == 7);
    CHECK(hwt_child_destroy(child) == 0);
}
static void prebirth_descriptor_exhaustion(void)
{
    int saved[3];
    for (int i = 0; i < 3; ++i) { saved[i] = fcntl(i, F_DUPFD_CLOEXEC, 64); CHECK(saved[i] >= 64); }
    struct rlimit previous; CHECK(getrlimit(RLIMIT_NOFILE, &previous) == 0);
    struct rlimit limit = previous; limit.rlim_cur = 23; CHECK(setrlimit(RLIMIT_NOFILE, &limit) == 0);
    for (int i = 0; i < 3; ++i) CHECK(close(i) == 0);
    struct hwt_child *child = hwt_child_prepare(); CHECK(child != NULL);
    char *arguments[] = { executable, "--fixture", NULL };
    int result = hwt_child_launch(child, executable, arguments, environ, NULL);
    for (int i = 0; i < 3; ++i) { CHECK(dup2(saved[i], i) == i); CHECK(close(saved[i]) == 0); }
    CHECK(setrlimit(RLIMIT_NOFILE, &previous) == 0);
    CHECK(result == EMFILE); CHECK(!hwt_child_snapshot(child).created);
    CHECK(!hwt_child_snapshot(child).identity_retained);
    CHECK(hwt_child_terminate(child) == EINVAL); CHECK(hwt_child_close(child) == 0);
    CHECK(hwt_child_destroy(child) == 0);
}
static void owned_input_shutdown(void)
{
    struct hwt_child *child = launch_fixture("--input-eof", NULL); ready(child);
    int previous = hwt_child_stream(child, HWT_STREAM_INPUT);
    CHECK(hwt_child_close_input(child) == 0); CHECK(hwt_child_stream(child, HWT_STREAM_INPUT) == -1);
    int file = open("/dev/null", O_RDONLY | O_CLOEXEC); CHECK(file >= 0);
    if (file != previous) { CHECK(dup2(file, previous) == previous); CHECK(close(file) == 0); }
    close_child(child); CHECK(hwt_child_snapshot(child).status_known && hwt_child_snapshot(child).status == 31);
    CHECK(fcntl(previous, F_GETFD) >= 0); CHECK(close(previous) == 0);
    CHECK(hwt_child_destroy(child) == 0);
}
static void same_numeric_status_different_exit_kind(void)
{
    struct hwt_child *child = launch_fixture("--exit9", NULL); exited(child);
    CHECK(hwt_child_snapshot(child).status == SIGKILL);
    CHECK(hwt_child_snapshot(child).status_code == CLD_EXITED);
    close_child(child); CHECK(hwt_child_destroy(child) == 0);
}
static int denied_waitid(void)
{
    struct hwt_child *child = launch_fixture("--exit", NULL);
    int64_t deadline = now_ms() + 5000;
    while (hwt_child_poll_exit(child) == HWT_EXIT_PENDING) CHECK(now_ms() < deadline);
    CHECK(hwt_child_poll_exit(child) == HWT_EXIT_CONFIRMED);
    struct sock_filter instructions[] = {
        BPF_STMT(BPF_LD | BPF_W | BPF_ABS, (unsigned)offsetof(struct seccomp_data, arch)),
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, AUDIT_ARCH_X86_64, 1, 0),
        BPF_STMT(BPF_RET | BPF_K, SECCOMP_RET_KILL_PROCESS),
        BPF_STMT(BPF_LD | BPF_W | BPF_ABS, (unsigned)offsetof(struct seccomp_data, nr)),
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, SYS_waitid, 0, 1),
        BPF_STMT(BPF_RET | BPF_K, SECCOMP_RET_ERRNO | ECHILD),
        BPF_STMT(BPF_RET | BPF_K, SECCOMP_RET_ALLOW)
    };
    struct sock_fprog filter = { .len = (unsigned short)(sizeof(instructions) / sizeof(instructions[0])), .filter = instructions };
    CHECK(prctl(PR_SET_NO_NEW_PRIVS, 1UL, 0UL, 0UL, 0UL) == 0);
    CHECK(prctl(PR_SET_SECCOMP, (unsigned long)SECCOMP_MODE_FILTER, (unsigned long)(uintptr_t)&filter, 0UL, 0UL) == 0);
    CHECK(hwt_child_reap(child) == ECHILD);
    CHECK(!hwt_child_snapshot(child).reaped && hwt_child_snapshot(child).reap_error == ECHILD);
    CHECK(hwt_child_close(child) == EBUSY && hwt_child_destroy(child) == EBUSY);
    /* Intentionally unresolved fixture exits; it never reports reaping/close
     * success. Its native parent observes only this fixture's own exact exit. */
    return 0;
}
static atomic_bool allocator_done;
static atomic_uint allocator_progress;
static void *allocate_until_done(void *unused)
{
    (void)unused;
    while (!atomic_load_explicit(&allocator_done, memory_order_acquire)) {
        unsigned char *memory = malloc(4096); CHECK(memory != NULL);
        memset(memory, 0xA5, 4096); atomic_signal_fence(memory_order_seq_cst); free(memory);
        (void)atomic_fetch_add_explicit(&allocator_progress, 1, memory_order_release);
    }
    return NULL;
}
static void native_multithreaded_exec(void)
{
    atomic_store(&allocator_done, false); pthread_t allocator;
    CHECK(pthread_create(&allocator, NULL, allocate_until_done, NULL) == 0);
    for (int i = 0; i < 10; ++i) {
        struct hwt_child *child = launch_fixture("--fixture", NULL); ready(child);
        unsigned before = atomic_load_explicit(&allocator_progress, memory_order_acquire);
        int64_t deadline = now_ms() + 5000;
        while (atomic_load_explicit(&allocator_progress, memory_order_acquire) == before) CHECK(now_ms() < deadline);
        CHECK(write(hwt_child_stream(child, HWT_STREAM_INPUT), "E", 1) == 1);
        close_child(child); CHECK(hwt_child_destroy(child) == 0);
    }
    atomic_store_explicit(&allocator_done, true, memory_order_release);
    CHECK(pthread_join(allocator, NULL) == 0);
}
static void deny_syscall(int number, unsigned error, int descriptor)
{
    struct sock_filter no_argument[] = {
        BPF_STMT(BPF_LD | BPF_W | BPF_ABS, (unsigned)offsetof(struct seccomp_data, arch)),
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, AUDIT_ARCH_X86_64, 1, 0),
        BPF_STMT(BPF_RET | BPF_K, SECCOMP_RET_KILL_PROCESS),
        BPF_STMT(BPF_LD | BPF_W | BPF_ABS, (unsigned)offsetof(struct seccomp_data, nr)),
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, (unsigned)number, 0, 1),
        BPF_STMT(BPF_RET | BPF_K, SECCOMP_RET_ERRNO | error),
        BPF_STMT(BPF_RET | BPF_K, SECCOMP_RET_ALLOW)
    };
    struct sock_filter with_argument[] = {
        BPF_STMT(BPF_LD | BPF_W | BPF_ABS, (unsigned)offsetof(struct seccomp_data, arch)),
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, AUDIT_ARCH_X86_64, 1, 0),
        BPF_STMT(BPF_RET | BPF_K, SECCOMP_RET_KILL_PROCESS),
        BPF_STMT(BPF_LD | BPF_W | BPF_ABS, (unsigned)offsetof(struct seccomp_data, nr)),
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, (unsigned)number, 0, 3),
        BPF_STMT(BPF_LD | BPF_W | BPF_ABS, (unsigned)offsetof(struct seccomp_data, args[0])),
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, (unsigned)descriptor, 0, 1),
        BPF_STMT(BPF_RET | BPF_K, SECCOMP_RET_ERRNO | error),
        BPF_STMT(BPF_RET | BPF_K, SECCOMP_RET_ALLOW)
    };
    struct sock_fprog filter = descriptor < 0
        ? (struct sock_fprog) { (unsigned short)(sizeof(no_argument) / sizeof(no_argument[0])), no_argument }
        : (struct sock_fprog) { (unsigned short)(sizeof(with_argument) / sizeof(with_argument[0])), with_argument };
    CHECK(prctl(PR_SET_NO_NEW_PRIVS, 1UL, 0UL, 0UL, 0UL) == 0);
    CHECK(prctl(PR_SET_SECCOMP, (unsigned long)SECCOMP_MODE_FILTER, (unsigned long)(uintptr_t)&filter, 0UL, 0UL) == 0);
}
_Noreturn static void leave_fixture(void)
{
    (void)syscall(SYS_exit_group, 0); (void)syscall(SYS_exit, 0); __builtin_trap();
}
_Noreturn static void denied_close(unsigned error, bool after_birth)
{
    deny_syscall(SYS_close, error, after_birth ? 16 : 6);
    struct hwt_child *child = hwt_child_prepare(); CHECK(child != NULL);
    char *arguments[] = { executable, "--fixture", NULL };
    CHECK(hwt_child_launch(child, executable, arguments, environ, NULL) == (int)error);
    CHECK(hwt_child_snapshot(child).created == after_birth);
    CHECK(hwt_child_snapshot(child).unknown_closes == 1 && hwt_child_snapshot(child).close_error == (int)error);
    if (after_birth) {
        ready(child); CHECK(hwt_child_terminate(child) == 0); exited(child); streams_eof(child);
    }
    CHECK(hwt_child_close(child) == (int)error); CHECK(hwt_child_destroy(child) == EBUSY);
    CHECK(write(STDOUT_FILENO, "checked", 7) == 7); leave_fixture();
}
_Noreturn static void denied_exit(bool both)
{
    char path[] = "/tmp/hwt-denied-exit-XXXXXX";
    int script = mkstemp(path); CHECK(script >= 0);
    const char contents[] = "#!/no-such-hwt-interpreter\n";
    CHECK(write(script, contents, sizeof(contents) - 1) == (ssize_t)sizeof(contents) - 1);
    CHECK(fchmod(script, 0700) == 0); CHECK(close(script) == 0);
    struct rlimit no_core = { 0, 0 }; CHECK(setrlimit(RLIMIT_CORE, &no_core) == 0);
    deny_syscall(SYS_exit_group, EPERM, -1); if (both) deny_syscall(SYS_exit, EPERM, -1);
    struct hwt_child *child = hwt_child_prepare(); CHECK(child != NULL); char *arguments[] = { path, NULL };
    CHECK(hwt_child_launch(child, path, arguments, environ, NULL) == 0); exited(child);
    struct hwt_exec_fact execution = hwt_child_read_exec_error(child);
    CHECK(execution.state == HWT_EXEC_REPORTED_CLOSED && execution.error == ENOENT);
    CHECK(hwt_child_snapshot(child).status == (both ? SIGILL : 127));
    CHECK(both ? hwt_child_snapshot(child).status_code != CLD_EXITED : hwt_child_snapshot(child).status_code == CLD_EXITED);
    close_child(child); CHECK(hwt_child_destroy(child) == 0); CHECK(unlink(path) == 0);
    CHECK(write(STDOUT_FILENO, "checked", 7) == 7); leave_fixture();
}
static void denial_fixture(const char *mode, bool trap)
{
    struct hwt_child *child = launch_fixture(mode, NULL);
    char marker[7]; read_exact(hwt_child_stream(child, HWT_STREAM_OUTPUT), marker, sizeof(marker));
    CHECK(memcmp(marker, "checked", sizeof(marker)) == 0); exited(child);
    CHECK(hwt_child_snapshot(child).status == (trap ? SIGILL : 0));
    CHECK(trap ? hwt_child_snapshot(child).status_code != CLD_EXITED : hwt_child_snapshot(child).status_code == CLD_EXITED);
    close_child(child); CHECK(hwt_child_destroy(child) == 0);
}
static void exact_signal_mask_restore(void)
{
    uint64_t original, chosen, observed;
    CHECK(syscall(SYS_rt_sigprocmask, SIG_SETMASK, NULL, &original, sizeof(original)) == 0);
    chosen = original | (UINT64_C(1) << (SIGUSR1 - 1)) | (UINT64_C(1) << 31);
    CHECK(syscall(SYS_rt_sigprocmask, SIG_SETMASK, &chosen, NULL, sizeof(chosen)) == 0);
    struct hwt_child *child = launch_fixture("--fixture", NULL);
    CHECK(syscall(SYS_rt_sigprocmask, SIG_SETMASK, NULL, &observed, sizeof(observed)) == 0);
    CHECK(chosen == observed);
    CHECK(syscall(SYS_rt_sigprocmask, SIG_SETMASK, &original, NULL, sizeof(original)) == 0);
    ready(child); CHECK(write(hwt_child_stream(child, HWT_STREAM_INPUT), "E", 1) == 1); close_child(child); CHECK(hwt_child_destroy(child) == 0);
}

int main(int count, char **arguments)
{
    if (count >= 2 && strcmp(arguments[1], "--exit") == 0) return 23;
    if (count >= 2 && strcmp(arguments[1], "--exit9") == 0) return 9;
    if (count >= 2 && strncmp(arguments[1], "--deny-", 7) == 0) {
        CHECK(realpath(arguments[0], executable) != NULL);
        if (strcmp(arguments[1], "--deny-exit-group") == 0) denied_exit(false);
        if (strcmp(arguments[1], "--deny-both-exits") == 0) denied_exit(true);
        if (strcmp(arguments[1], "--deny-close-before") == 0) denied_close(EPERM, false);
        if (strcmp(arguments[1], "--deny-close-eintr") == 0) denied_close(EINTR, false);
        if (strcmp(arguments[1], "--deny-close-after") == 0) denied_close(EPERM, true);
    }
    if (count >= 2 && strcmp(arguments[1], "--deny-waitid") == 0) {
        CHECK(realpath(arguments[0], executable) != NULL); return denied_waitid();
    }
    if (count >= 2 && strcmp(arguments[1], "--input-eof") == 0) {
        if (write(STDOUT_FILENO, "ready", 5) != 5) return 92;
        unsigned char command;
        return read(STDIN_FILENO, &command, 1) == 0 ? 31 : 93;
    }
    if (count >= 2 && strcmp(arguments[1], "--fixture") == 0) {
        if (count > 2 && arguments[2] != NULL) {
            int descriptor = atoi(arguments[2]);
            if (fcntl(descriptor, F_GETFD) >= 0 || errno != EBADF) return 91;
        }
        if (write(STDOUT_FILENO, "ready", 5) != 5) return 92;
        unsigned char command;
        if (read(STDIN_FILENO, &command, 1) != 1 || command != 'E') return 93;
        const unsigned char bytes[] = { 'd', 'o', 'n', 'e', 0, 255 };
        if (write(STDOUT_FILENO, bytes, sizeof(bytes)) != (ssize_t)sizeof(bytes)) return 94;
        if (write(STDERR_FILENO, "stderr\n", 7) != 7) return 95;
        return 7;
    }
    CHECK(realpath(arguments[0], executable) != NULL);
    empty_and_invalid(); puts("PASS native-01 | unused/invalid/one-use");
    graceful_and_binary(); puts("PASS native-02 | actual exec/binary stdio/status/close fences");
    exact_kill(); puts("PASS native-03 | original creation pidfd signal/independent exit/reap");
    already_exited(); puts("PASS native-04 | early exit retains exact identity");
    independent_exact_targets(); puts("PASS native-05 | concurrent receipts never substitute another live child's target");
    exec_failure(); puts("PASS native-06 | created child and exec failure retain both causes");
    high_descriptor_whitelist(); puts("PASS native-07 | complete fd whitelist above lowered soft limit");
    stdio_collision(false); puts("PASS native-08 | closed stdio cannot alias owned pipe endpoints");
    stdio_collision(true); puts("PASS native-09 | closed stdio and RLIMIT24 require no post-birth fd relocation");
    prebirth_descriptor_exhaustion(); puts("PASS native-10 | actual EMFILE refuses before birth and loses no target");
    owned_input_shutdown(); puts("PASS native-11 | owned early input shutdown cannot close a reused descriptor");
    same_numeric_status_different_exit_kind(); puts("PASS native-12 | exit9 is distinct from SIGKILL by exact si_code");
    struct hwt_child *denied = launch_fixture("--deny-waitid", NULL); exited(denied);
    CHECK(hwt_child_snapshot(denied).status_known && hwt_child_snapshot(denied).status == 0);
    close_child(denied); CHECK(hwt_child_destroy(denied) == 0);
    puts("PASS native-13 | actual ECHILD-denial cannot fabricate reaping or release");
    native_multithreaded_exec(); puts("PASS native-14 | native multithreaded parent uses fixed child path with eager binding");
    denial_fixture("--deny-close-before", false); puts("PASS native-15 | denied relocation close retains unknown and prevents birth");
    denial_fixture("--deny-close-eintr", false); puts("PASS native-16 | synthetic EINTR close cannot erase ownership");
    denial_fixture("--deny-close-after", false); puts("PASS native-17 | post-birth close failure retains exact target and original cause");
    denial_fixture("--deny-exit-group", false); puts("PASS native-18 | denied exit_group uses fixed thread-exit fallback");
    denial_fixture("--deny-both-exits", true); puts("PASS native-19 | both denied exit syscalls terminate by controlled hardware trap");
    exact_signal_mask_restore(); puts("PASS native-20 | exact parent signal mask restored including reserved bit");
    return 0;
}
