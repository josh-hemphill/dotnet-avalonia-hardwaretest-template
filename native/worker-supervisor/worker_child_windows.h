#ifndef HWT_WORKER_CHILD_WINDOWS_H
#define HWT_WORKER_CHILD_WINDOWS_H

#ifndef _WIN32
#error This private native-supervisor API requires Windows.
#endif
#include <windows.h>
#include <stdbool.h>

/* Not a managed-process launcher. Only the isolated native supervisor creates
 * a Worker. One controller owns all mutation. After synchronized publication,
 * one preowned termination actor may use the immutable creation identity.
 * All actual users must join before close/destroy; this API is not a mutex. */
struct hwt_windows_child;
enum hwt_windows_exit { HWT_WINDOWS_PENDING, HWT_WINDOWS_EXITED, HWT_WINDOWS_UNKNOWN };
enum hwt_windows_stream { HWT_WINDOWS_INPUT, HWT_WINDOWS_OUTPUT, HWT_WINDOWS_ERROR };
struct hwt_windows_facts {
    bool launch_claimed, created, birth_unknown, identity_retained;
    bool resumed, exit_observed, status_known;
    DWORD status, launch_error, resume_error, observation_error, close_error;
    unsigned unknown_closes;
};

struct hwt_windows_child *hwt_windows_child_prepare(void);
struct hwt_windows_facts hwt_windows_child_snapshot(const struct hwt_windows_child *child);
/* Writable, bounded, prebuilt command line; explicit double-NUL environment.
 * No shell, PATH resolution, inherited environment or implicit retry. Buffers
 * remain valid through the synchronous call. All bootstrap/seal prerequisites
 * must already hold before birth, even though the child is initially suspended.
 * Launch is one-use. A nonzero result does not erase a successful OS creation. */
DWORD hwt_windows_child_launch(struct hwt_windows_child *child,
    const wchar_t *image, wchar_t *command_line, const wchar_t *environment,
    const wchar_t *directory);
DWORD hwt_windows_child_resume(struct hwt_windows_child *child);
/* Borrowed only; a pump never closes it or obtains the process/thread handle. */
HANDLE hwt_windows_child_stream(const struct hwt_windows_child *child, enum hwt_windows_stream stream);
enum hwt_windows_exit hwt_windows_child_poll_exit(struct hwt_windows_child *child);
/* No PID lookup, OpenProcess, tree walk, or favorable exit inference. */
DWORD hwt_windows_child_terminate(struct hwt_windows_child *child);
/* Explicit hard-input shutdown after all input users join, not ordinary cut. */
DWORD hwt_windows_child_close_input(struct hwt_windows_child *child);
/* All observers/terminate/resume/pumps must join first. Created children need
 * positive exact-handle exit; unknown birth or close prevents destruction. */
DWORD hwt_windows_child_close(struct hwt_windows_child *child);
DWORD hwt_windows_child_destroy(struct hwt_windows_child *child);

#endif
