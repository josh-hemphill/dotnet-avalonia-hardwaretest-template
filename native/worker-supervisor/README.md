# Native Worker supervisor work in progress

This directory contains disconnected Linux and Windows exact-child backends,
native process fixtures, a shared startup/deadline memory ABI, and fixed mutual
proof codecs backed by platform crypto, and Linux mapping/ancillary receipts.
The complete
supervisor, authenticated capability transfer and IO, pumps, managed parent
enrollment and application cutover are not implemented. This code must not
enable physical instrument access. See WINDOWS.md and MAILBOX.md for their
separate evidence and integration limits; AUTH.md covers the proof codec.
RIGHTS.md covers actual disconnected Unix descriptor receipt and its cleanup
limits; it does not qualify authenticated bootstrap admission.

The Linux exact-child primitive requires x64 and Linux 5.9 or later, including
actual availability of `clone3`, pidfds, `waitid(P_PIDFD)` and `close_range` under
the deployment's syscall policy. It fails closed instead of signaling a numeric
PID. Native child creation belongs in the separate native supervisor process,
never in the managed Host's process and wait domain.

The complete proposed supervisor also requires actual `SO_NETNS_COOKIE` socket
namespace binding: upstream Linux 5.14 or an explicitly qualified backport,
matching headers and runtime policy support. The 5.9 child-primitive baseline
does not qualify the complete supervisor on 5.9–5.13. These are private app
supervisor requirements; neutral SDK/calculation packages do not acquire them.

`hwt_child_prepare` allocates one opaque receipt before OS entry. Its launch is
one-use even after rejection or unused closure. The creation pidfd is stored by
the kernel directly in that retained receipt. Standard descriptor holes are
reserved before creation, so descriptor exhaustion cannot strand a pidfd in a
slot which ordinary stdio restoration overwrites. Descriptor inheritance uses
a complete whitelist, including descriptors above a lowered soft limit.

One controller owns launch, observation, exec-error reads, reaping and snapshots.
Any handoff of this mutation ownership requires synchronized publication after
launch returns. The separately preowned termination actor may concurrently use
only the immutable published identity. Other threads receive copied facts under
the supervisor's short gate, not access to mutable receipt fields. Streams are
borrowed by prepared pumps; pumps never close their descriptor numbers. After
every actual input user joins, the controller may call `hwt_child_close_input`
for the separately committed hard input shutdown. Ordinary admission cut is not
that shutdown: committed sends and the fixed Abort remain valid on open transport.

Every native user, including a committed but held termination call, observer,
reaper, exec reader and all pumps, must join before whole close or destruction.
Exact kernel exit and successful reaping are additional requirements for a
created child. Unexpected `ECHILD` stays unresolved in this exclusive-reaper
topology. Exit kind (`si_code`) and status (`si_status`) are distinct. Exec error
observation distinguishes pending, no-record EOF, a closed error record and
unknown observation. No-record EOF is never proof of successful exec or exit.
An early exec poll returns non-latching `Unbound`; a prelaunch input shutdown is
refused with `ENOTCONN`. A failed close, even synthetic `EINTR`, retains a separate
unknown-close obligation and prevents destruction. Descriptor numbers are never
retried after ambiguous close. Setup refuses child creation on relocation close
failure, and a later cleanup failure never erases an already-created pidfd.

The post-clone trampoline has only fixed async-signal-safe operations and raw
Linux x64 signal syscalls, including libc-reserved signal numbers. Compile and
link the entire native supervisor with eager binding before any threads start;
the validated Linux test command uses `-fno-plt -Wl,-z,now`. Qualification must
inspect the actual final ELF's binding flags and child call graph. Never load
untrusted code or run callbacks in this native supervisor. Its creator thread
must live through the actual child's settlement.
The fixed child error path falls back from `exit_group` to `exit`, then to a
hardware trap if a syscall-denial policy rejects both. It never assumes a
termination syscall cannot return and never falls through into arbitrary code.

Example native-only check, run from the repository root:

```sh
cc -std=c11 -Wall -Wextra -Werror -Wpedantic -O2 -fno-plt \
  -fstack-protector-strong -D_FORTIFY_SOURCE=3 -Wl,-z,now -pthread \
  native/worker-supervisor/worker_child_linux.c \
  native/worker-supervisor/tests/worker_child_linux_tests.c \
  -o /tmp/worker-child-tests
timeout 30s /tmp/worker-child-tests
```

The syscall-denial fixture intentionally exits with an unresolved reaping receipt
in its own native process. It asserts that denial cannot be reported as positive
reaping or release. It does not run an instrument provider or alter the caller's
syscall policy.
