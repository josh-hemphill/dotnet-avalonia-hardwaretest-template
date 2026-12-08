#ifndef HWT_WORKER_CHILD_H
#define HWT_WORKER_CHILD_H

#include <stdbool.h>
#include <stdint.h>

/* Private native-supervisor API. The managed Host never calls clone or owns a
 * numeric process target. Prepare the receipt before any child can exist. */
enum hwt_exit_state { HWT_EXIT_PENDING, HWT_EXIT_CONFIRMED, HWT_EXIT_UNKNOWN };
enum hwt_exec_stage { HWT_EXEC_NO_RECORD, HWT_EXEC_SETUP, HWT_EXEC_IMAGE };
enum hwt_exec_state { HWT_EXEC_UNBOUND, HWT_EXEC_PENDING, HWT_EXEC_UNUSED,
    HWT_EXEC_EOF_NO_RECORD, HWT_EXEC_REPORTED_CLOSED, HWT_EXEC_UNKNOWN };
struct hwt_exec_fact { enum hwt_exec_state state; enum hwt_exec_stage stage; int error; };

/* Concurrency contract: one native controller owns all mutation and snapshots.
 * Ownership can move only via a synchronized publication after launch returns.
 * Immutable bound identity may be used by the independently preowned terminate
 * actor after that publication. It and EVERY native syscall/observer/reaper,
 * exec-reader and pump must join before close/destroy; no snapshot or mutable
 * operation races those calls. Publish copied facts under the supervisor gate,
 * never let other threads inspect receipt fields. No receipt API is a mutex. */

struct hwt_child;
enum hwt_child_stream { HWT_STREAM_INPUT, HWT_STREAM_OUTPUT, HWT_STREAM_ERROR };
struct hwt_child_facts {
    bool created;
    bool identity_retained;
    bool exit_observed;
    bool reaped;
    bool status_known;
    int status;
    int status_code; /* Linux si_code, retained independently of si_status. */
    int launch_error;
    int signal_restore_error;
    int observation_error;
    int reap_error;
    int close_error;
    unsigned unknown_closes;
};

struct hwt_child *hwt_child_prepare(void);
struct hwt_child_facts hwt_child_snapshot(const struct hwt_child *child);
/* Borrowed only for the preowned pump. No ownership transfer or pidfd access. */
int hwt_child_stream(const struct hwt_child *child, enum hwt_child_stream stream);
int hwt_child_destroy(struct hwt_child *child);
/* Zero means creation succeeded; a nonzero result never erases created/pidfd.
 * argv/envp and all strings must remain immutable through this synchronous call.
 * Native supervisor's creating thread stays alive through child settlement. */
int hwt_child_launch(struct hwt_child *child, const char *executable,
    char *const argv[], char *const envp[], const char *directory);
enum hwt_exit_state hwt_child_poll_exit(struct hwt_child *child);
/* Raw exact-target call only. Caller owns the preaccepted one-shot kill
 * commitment and joins the call independently from positive exit observation. */
int hwt_child_terminate(struct hwt_child *child);
int hwt_child_reap(struct hwt_child *child);
/* EOF is NOT exec success. Pending, clean no-record EOF, a fully closed error
 * record, and retained malformed/IO failure are distinct terminal observations. */
struct hwt_exec_fact hwt_child_read_exec_error(struct hwt_child *child);
/* After explicit hard input retirement (NOT ordinary cut) and all exact input
 * users have joined. Invalidates receipt slot before closing; borrowers never
 * close descriptor numbers themselves. */
int hwt_child_close_input(struct hwt_child *child);
/* Requires ALL native users already joined. Refuses a created child without
 * positive exit plus settled reaping. Never kills or guesses exit. */
int hwt_child_close(struct hwt_child *child);

#endif
