#define _GNU_SOURCE
#include "worker_child.h"

#if !defined(__linux__) || !defined(__x86_64__)
#error This creation implementation requires Linux x64.
#endif

#include <errno.h>
#include <fcntl.h>
#include <limits.h>
#include <linux/sched.h>
#include <poll.h>
#include <signal.h>
#include <stddef.h>
#include <stdlib.h>
#include <string.h>
#include <sys/prctl.h>
#include <sys/resource.h>
#include <sys/stat.h>
#include <sys/syscall.h>
#include <sys/types.h>
#include <sys/wait.h>
#include <unistd.h>

struct hwt_child {
    int pidfd, input_write, output_read, error_read, exec_error_read, diagnostic_pid;
    bool launch_claimed, created, exit_observed, reaped, status_known;
    int status, status_code, launch_error, signal_restore_error, observation_error, reap_error, close_error;
    unsigned exec_bytes;
    unsigned char exec_record[12];
    struct hwt_exec_fact exec_fact;
    unsigned unknown_closes;
    struct { int descriptor, error; } unknown_close[32];
};

struct hwt_child *hwt_child_prepare(void)
{
    struct hwt_child *child = malloc(sizeof(*child));
    if (child == NULL) return NULL;
    memset(child, 0, sizeof(*child));
    child->pidfd = child->input_write = child->output_read = -1;
    child->error_read = child->exec_error_read = -1;
    return child;
}
struct hwt_child_facts hwt_child_snapshot(const struct hwt_child *child)
{
    return (struct hwt_child_facts) {
        .created = child->created, .identity_retained = child->pidfd >= 0,
        .exit_observed = child->exit_observed, .reaped = child->reaped,
        .status_known = child->status_known, .status = child->status, .status_code = child->status_code,
        .launch_error = child->launch_error, .signal_restore_error = child->signal_restore_error,
        .observation_error = child->observation_error, .reap_error = child->reap_error, .close_error = child->close_error,
        .unknown_closes = child->unknown_closes
    };
}
int hwt_child_stream(const struct hwt_child *child, enum hwt_child_stream stream)
{
    switch (stream) {
        case HWT_STREAM_INPUT: return child->input_write;
        case HWT_STREAM_OUTPUT: return child->output_read;
        case HWT_STREAM_ERROR: return child->error_read;
        default: return -1;
    }
}
int hwt_child_destroy(struct hwt_child *child)
{
    if (child->pidfd >= 0 || child->input_write >= 0 || child->output_read >= 0
        || child->error_read >= 0 || child->exec_error_read >= 0 || !child->launch_claimed
        || child->unknown_closes != 0) return EBUSY;
    free(child); return 0;
}

static void close_one(int *descriptor, struct hwt_child *owner)
{
    int fd = *descriptor;
    *descriptor = -1;
    /* A syscall policy can reject close before the kernel touches the slot,
     * including synthetic EINTR. Never retry a potentially reused number.
     * Retain the unknown close obligation and forbid successful destruction. */
    if (fd >= 0 && close(fd) != 0) {
        int error = errno;
        if (owner->close_error == 0) owner->close_error = error;
        unsigned index = owner->unknown_closes++;
        if (index < sizeof(owner->unknown_close) / sizeof(owner->unknown_close[0])) {
            owner->unknown_close[index].descriptor = fd;
            owner->unknown_close[index].error = error;
        }
    }
}

static int make_pipe(int pair[2])
{
    pair[0] = pair[1] = -1;
    return pipe2(pair, O_CLOEXEC);
}

static int move_child_end(int *descriptor, struct hwt_child *owner)
{
    int moved = fcntl(*descriptor, F_DUPFD_CLOEXEC, 16);
    if (moved < 0) return -1;
    close_one(descriptor, owner);
    *descriptor = moved;
    if (owner->close_error != 0) { errno = owner->close_error; return -1; }
    return 0;
}

/* The clone child executes ONLY audited async-signal-safe calls in this fixed
 * trampoline. Signals remain blocked until all caught dispositions are reset.
 * No managed/Rust runtime, allocation, callback, logging or stdio runs here. */
_Noreturn __attribute__((noinline)) static void child_error(int fd, enum hwt_exec_stage stage, int error)
{
    unsigned char record[12] = { 'H', 'W', 'E', 1,
        (unsigned char)stage, 0, 0, 0,
        (unsigned char)error, (unsigned char)((unsigned)error >> 8),
        (unsigned char)((unsigned)error >> 16), (unsigned char)((unsigned)error >> 24) };
    size_t offset = 0;
    while (offset < sizeof(record)) {
        ssize_t written = syscall(SYS_write, fd, record + offset, sizeof(record) - offset);
        if (written > 0) offset += (size_t)written;
        else if (written < 0 && errno == EINTR) continue;
        else break;
    }
    (void)syscall(SYS_exit_group, 127);
    (void)syscall(SYS_exit, 127);
    /* An errno-returning policy can deny both termination syscalls. A fixed
     * hardware trap is still a defined terminal path, never C fallthrough. */
    __builtin_trap();
}

_Noreturn __attribute__((noinline)) static void child_exec(const char *executable, char *const argv[], char *const envp[],
    const char *directory, int input, int output, int error, int exec_error,
    pid_t expected_parent)
{
    /* Linux x64 kernel ABI, including libc-reserved signals. The libc signal
     * wrappers deliberately omit those numbers from masks/disposition changes,
     * which would leave inherited runtime handlers eligible before exec. */
    struct kernel_action { uintptr_t handler, flags, restorer; uint64_t mask; } action = { 0, 0, 0, 0 };
    for (int number = 1; number < NSIG; ++number) {
        if (number == SIGKILL || number == SIGSTOP) continue;
        if (syscall(SYS_rt_sigaction, number, &action, NULL, sizeof(uint64_t)) != 0)
            child_error(exec_error, HWT_EXEC_SETUP, errno);
    }
    if (syscall(SYS_prctl, PR_SET_PDEATHSIG, (unsigned long)SIGKILL, 0UL, 0UL, 0UL) != 0)
        child_error(exec_error, HWT_EXEC_SETUP, errno);
    if (syscall(SYS_getppid) != expected_parent) child_error(exec_error, HWT_EXEC_SETUP, ECHILD);
    if (syscall(SYS_dup2, input, STDIN_FILENO) < 0 || syscall(SYS_dup2, output, STDOUT_FILENO) < 0
        || syscall(SYS_dup2, error, STDERR_FILENO) < 0)
        child_error(exec_error, HWT_EXEC_SETUP, errno);
    if (directory != NULL && syscall(SYS_chdir, directory) != 0) child_error(exec_error, HWT_EXEC_SETUP, errno);
    /* Explicit complete whitelist, including descriptors above a lowered
     * RLIMIT_NOFILE. This implementation requires Linux 5.9 close_range. */
    if (syscall(SYS_close_range, 3U, (unsigned)exec_error - 1U, 0) != 0
        || syscall(SYS_close_range, (unsigned)exec_error + 1U, UINT_MAX, 0) != 0)
        child_error(exec_error, HWT_EXEC_SETUP, errno);
    uint64_t worker_mask = 0;
    if (syscall(SYS_rt_sigprocmask, SIG_SETMASK, &worker_mask, NULL, sizeof(worker_mask)) != 0)
        child_error(exec_error, HWT_EXEC_SETUP, errno);
    (void)syscall(SYS_execve, executable, argv, envp);
    child_error(exec_error, HWT_EXEC_IMAGE, errno);
}

int hwt_child_launch(struct hwt_child *child, const char *executable,
    char *const argv[], char *const envp[], const char *directory)
{
    if (child->launch_claimed) return EALREADY;
    child->launch_claimed = true;
    if (child->created || child->pidfd >= 0 || child->input_write >= 0
        || executable == NULL || executable[0] != '/' || argv == NULL || envp == NULL) {
        child->launch_error = EINVAL; return EINVAL;
    }
    int input[2] = { -1, -1 }, output[2] = { -1, -1 };
    int error[2] = { -1, -1 }, exec_error[2] = { -1, -1 };
    int reserved_stdio[3] = { -1, -1, -1 };
    uint64_t blocked = UINT64_MAX, previous = 0;
    bool changed_mask = false;
    int failure = 0;
    struct sigaction child_action;
    if (sigaction(SIGCHLD, NULL, &child_action) != 0) {
        failure = errno; goto finished;
    }
    if (child_action.sa_handler == SIG_IGN || (child_action.sa_flags & SA_NOCLDWAIT)) {
        failure = ENOTSUP; goto finished;
    }
    /* No valid fd can be UINT_MAX. Probe the actual required syscall without
     * changing descriptor ownership; syscall policy failure stays no-child. */
    if (syscall(SYS_close_range, UINT_MAX, UINT_MAX, 0) != 0) {
        failure = errno; goto finished;
    }
    /* Occupy every closed standard slot BEFORE birth. A pidfd can then never
     * alias caller-restored stdio, including on EMFILE or any later failure.
     * The controller alone owns stdio setup throughout this synchronous call. */
    for (int fd = 0; fd < 3; ++fd) {
        if (fcntl(fd, F_GETFD) >= 0) continue;
        if (errno != EBADF) { failure = errno; goto finished; }
        int guard = open("/dev/null", O_RDWR | O_CLOEXEC);
        if (guard < 0) { failure = errno; goto finished; }
        reserved_stdio[fd] = guard;
        if (guard != fd) { failure = EBUSY; goto finished; }
    }
    if (make_pipe(input) != 0 || make_pipe(output) != 0
        || make_pipe(error) != 0 || make_pipe(exec_error) != 0) {
        failure = errno; goto finished;
    }
    if (move_child_end(&input[0], child) != 0 || move_child_end(&input[1], child) != 0
        || move_child_end(&output[0], child) != 0 || move_child_end(&output[1], child) != 0
        || move_child_end(&error[0], child) != 0 || move_child_end(&error[1], child) != 0
        || move_child_end(&exec_error[0], child) != 0 || move_child_end(&exec_error[1], child) != 0) {
        failure = errno; goto finished;
    }
    if (fcntl(exec_error[0], F_SETFL, O_NONBLOCK) != 0) {
        failure = errno; goto finished;
    }
    if (syscall(SYS_rt_sigprocmask, SIG_SETMASK, &blocked, &previous, sizeof(blocked)) != 0) {
        failure = errno; goto finished;
    }
    changed_mask = true;
    pid_t parent = getpid();
    struct clone_args args;
    memset(&args, 0, sizeof(args));
    args.flags = CLONE_PIDFD;
    args.pidfd = (uint64_t)(uintptr_t)&child->pidfd;
    args.exit_signal = SIGCHLD;
    long result = syscall(SYS_clone3, &args, sizeof(args));
    if (result == 0) child_exec(executable, argv, envp, directory, input[0], output[1], error[1],
        exec_error[1], parent);
    if (result < 0) { failure = errno; goto finished; }
    /* The kernel already wrote the creation pidfd into this preowned receipt.
     * Nothing after this line is permitted to erase or forget that identity. */
    child->created = true;
    child->diagnostic_pid = (int)result;
    child->input_write = input[1]; input[1] = -1;
    child->output_read = output[0]; output[0] = -1;
    child->error_read = error[0]; error[0] = -1;
    child->exec_error_read = exec_error[0]; exec_error[0] = -1;
    child->exec_fact.state = HWT_EXEC_PENDING;
    failure = 0;
finished:
    if (changed_mask && syscall(SYS_rt_sigprocmask, SIG_SETMASK, &previous, NULL, sizeof(previous)) != 0)
        child->signal_restore_error = errno;
    close_one(&input[0], child); close_one(&input[1], child);
    close_one(&output[0], child); close_one(&output[1], child);
    close_one(&error[0], child); close_one(&error[1], child);
    close_one(&exec_error[0], child); close_one(&exec_error[1], child);
    for (int fd = 0; fd < 3; ++fd) close_one(&reserved_stdio[fd], child);
    child->launch_error = failure;
    return failure ? failure : child->signal_restore_error ? child->signal_restore_error : child->close_error;
}

enum hwt_exit_state hwt_child_poll_exit(struct hwt_child *child)
{
    if (child->exit_observed) return HWT_EXIT_CONFIRMED;
    if (!child->created || child->pidfd < 0) { child->observation_error = EINVAL; return HWT_EXIT_UNKNOWN; }
    struct pollfd descriptor = { .fd = child->pidfd, .events = POLLIN };
    int result = poll(&descriptor, 1, 0);
    if (result < 0 && errno == EINTR) return HWT_EXIT_PENDING;
    if (result < 0) { child->observation_error = errno; return HWT_EXIT_UNKNOWN; }
    if (descriptor.revents & (POLLERR | POLLNVAL)) { child->observation_error = EIO; return HWT_EXIT_UNKNOWN; }
    if (result > 0 && (descriptor.revents & POLLIN)) {
        child->exit_observed = true; return HWT_EXIT_CONFIRMED;
    }
    return HWT_EXIT_PENDING;
}

int hwt_child_terminate(struct hwt_child *child)
{
    if (!child->created || child->pidfd < 0) return EINVAL;
    if (syscall(SYS_pidfd_send_signal, child->pidfd, SIGKILL, NULL, 0) == 0) return 0;
    return errno; /* ESRCH is not a positive exit observation. */
}

int hwt_child_reap(struct hwt_child *child)
{
    if (child->reaped) return 0;
    if (!child->exit_observed || !child->created || child->pidfd < 0) return EBUSY;
    siginfo_t info;
    memset(&info, 0, sizeof(info));
    if (waitid(P_PIDFD, (id_t)child->pidfd, &info, WEXITED | WNOHANG) != 0) {
        if (errno == EINTR) return EINTR;
        child->reap_error = errno; return errno;
    }
    if (info.si_pid == 0) return EAGAIN;
    child->reaped = true; child->status_known = true; child->status = info.si_status; child->status_code = info.si_code;
    return 0;
}

struct hwt_exec_fact hwt_child_read_exec_error(struct hwt_child *child)
{
    if (!child->created) return (struct hwt_exec_fact) {
        child->launch_claimed ? HWT_EXEC_UNUSED : HWT_EXEC_UNBOUND, HWT_EXEC_NO_RECORD, 0 };
    if (child->exec_fact.state != HWT_EXEC_PENDING) return child->exec_fact;
    if (child->exec_error_read < 0) return child->exec_fact = (struct hwt_exec_fact) { HWT_EXEC_UNKNOWN, HWT_EXEC_NO_RECORD, EBADF };
    while (true) {
        unsigned char extra;
        size_t remaining = sizeof(child->exec_record) - child->exec_bytes;
        ssize_t count = read(child->exec_error_read, remaining ? child->exec_record + child->exec_bytes : &extra,
            remaining ? remaining : 1);
        if (count > 0) {
            if (!remaining) return child->exec_fact = (struct hwt_exec_fact) { HWT_EXEC_UNKNOWN, HWT_EXEC_NO_RECORD, EPROTO };
            child->exec_bytes += (unsigned)count; continue;
        }
        if (count < 0 && errno == EINTR) continue;
        if (count < 0 && (errno == EAGAIN || errno == EWOULDBLOCK)) return child->exec_fact;
        if (count < 0) return child->exec_fact = (struct hwt_exec_fact) { HWT_EXEC_UNKNOWN, HWT_EXEC_NO_RECORD, errno };
        if (child->exec_bytes == 0) return child->exec_fact = (struct hwt_exec_fact) { HWT_EXEC_EOF_NO_RECORD, HWT_EXEC_NO_RECORD, 0 };
        if (child->exec_bytes != sizeof(child->exec_record))
            return child->exec_fact = (struct hwt_exec_fact) { HWT_EXEC_UNKNOWN, HWT_EXEC_NO_RECORD, EPROTO };
        break;
    }
    const unsigned char *record = child->exec_record;
    if (memcmp(record, "HWE\1", 4) != 0 || record[4] < HWT_EXEC_SETUP || record[4] > HWT_EXEC_IMAGE
        || record[5] || record[6] || record[7])
        return child->exec_fact = (struct hwt_exec_fact) { HWT_EXEC_UNKNOWN, HWT_EXEC_NO_RECORD, EPROTO };
    uint32_t value = (uint32_t)record[8] | (uint32_t)record[9] << 8
        | (uint32_t)record[10] << 16 | (uint32_t)record[11] << 24;
    if (value == 0 || value > INT_MAX)
        return child->exec_fact = (struct hwt_exec_fact) { HWT_EXEC_UNKNOWN, HWT_EXEC_NO_RECORD, EPROTO };
    return child->exec_fact = (struct hwt_exec_fact) { HWT_EXEC_REPORTED_CLOSED, (enum hwt_exec_stage)record[4], (int)value };
}
int hwt_child_close_input(struct hwt_child *child)
{
    if (!child->created) return ENOTCONN;
    close_one(&child->input_write, child); return child->close_error;
}

int hwt_child_close(struct hwt_child *child)
{
    if (child->created && (!child->exit_observed || !child->reaped)) return EBUSY;
    child->launch_claimed = true;
    close_one(&child->input_write, child);
    close_one(&child->output_read, child);
    close_one(&child->error_read, child);
    close_one(&child->exec_error_read, child);
    close_one(&child->pidfd, child);
    return child->close_error;
}
