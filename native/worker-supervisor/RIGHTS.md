# Linux ancillary ownership: disconnected primitive

`rights_linux` receives one startup-bound 32-byte consistency offer and actual
SCM_RIGHTS descriptors on a borrowed connected AF_UNIX SOCK_SEQPACKET socket.
It does not authenticate the socket, prove original clock epochs, create a
Worker or authorize Start/Ready/provider access. The complete R15 mutual role
proof and original-control reversed pinned endpoint-pair ACK must precede any
production unsealed capability send. The native bootstrap/controller and Root
gate are not integrated yet.

Prepare the opaque receipt and destination mapping owner before receiving.
One controller disables pthread cancellation for its whole owning role, owns
the original socket's exclusive receive/options lease, and excludes concurrent
recv/peek/handle replacement or receipt access. The private syscall buffers
remain valid and writable through return. These are integration obligations;
an allocation is not proof of a lease. No fresh receipt can rearm the same
startup/receive phase after either success or refusal. Socket closure and any
queued kernel rights remain in the separate original socket owner.

Check actual domain/type/protocol/connected peer and exact option lengths.
Enabled SO_PASSPIDFD refuses before reading any queued packet; only ENOPROTOOPT
means unavailable. The stable Linux option76/type4 ABI supports older userspace
headers. No other option error is accepted as absence. One MSG_DONTWAIT receive
also requests MSG_CMSG_CLOEXEC. EAGAIN/EINTR are terminal, not fresh startup
budgets. The controller's readiness poll/watchdog are separate roles.

For every nonnegative receive, including ZERO, first sweep the whole bounded
kernel ancillary span. Adopt every actual rights or defensive nonnegative
PIDFD slot before later refusal. PIDFD negative errno is not a descriptor;
descriptor0 is valid. Known credentials are refused metadata but do not stop
later rights collection. Unknown/malformed records preserve unresolved ancillary
ownership, even after known descriptors close, and prevent successful destroy.
Validate each typed payload length before adopting its contents. A malformed
PIDFD or rights record contributes no descriptor numbers. Later records with
valid boundaries and layouts still contribute their installed descriptors.
Do not interpret ordinary payload, metadata integers or alignment padding as FDs.
The fixed preallocated capacity covers Linux's 253 rights plus PIDFD/credentials.

Only one receiving kernel-normalized rights record with exactly two descriptors
and exact offer bytes is accepted. Linux may coalesce multiple sender records;
this primitive makes no sender-record-count claim. Permit the output CLOEXEC
echo, require no MSG_EOR, and refuse every other flag AFTER collecting rights.
In particular MSG_CTRUNC invalidates even an apparently valid two-descriptor
prefix. Linux releases rights that did not fit the receiver's descriptor table;
all actually installed returned ones still belong to the receipt. No malloc,
callback or user code runs after installation.

One move attempt passes the two live slots into `mailbox_linux`, which invalidates
them before fallible object/access/header/map validation. Expected original
object IDs and header values are trusted control inputs, not offered data.
Before-adoption refusal leaves the receipt owning both. After-adoption refusal
leaves only the mapping owner responsible. Its final seals remain mandatory.
Close is terminal for receive/move, invalidates slots before each one-time close,
attempts each independent descriptor, and retains exact unknown-close errors.
No retry of a possibly reused number; no successful destroy with unknown facts.

The fixtures use actual Unix delivery, real memfd mapping/final seals, open-FD
accounting, zero/short/long/wrong payloads, 0/1/3/253 rights, credentials preceding
rights, descriptor0, EOF/nonblocking/wrong type, and both mapping-failure sides.
Separate native subprocesses impose RLIMIT_NOFILE with 2/1/0 available slots and
deny a close with EINTR; the latter intentionally exits with unresolved ownership.
An explicitly test-only linker getter seam allows real PIDFD0 and -EMFILE records
past the otherwise mandatory production precheck to exercise defensive parsing.
A test-only recvmsg seam supplies unknown and malformed records, including
incorrectly sized PIDFD and rights records. The typed-record cases verify that
an unrelated descriptor stays open while later genuine rights are released.
The runner records the three PIDFD cases as unverified when the running kernel
returns ENOPROTOOPT. A host with SO_PASSPIDFD support must pass all three.
Those unresolved fixtures exit in their dedicated processes; they do not claim
successful native retirement. Neither seam is in production source or admission.

This primitive does not qualify the complete supervisor or hardware. No exact
minimum-kernel execution is claimed by tests running on a newer host. Windows
unnamed-section ownership, authenticated cross-process capability transfer,
Root preparation, full native pumps/watchdog/enrollment remain subsequent work.
