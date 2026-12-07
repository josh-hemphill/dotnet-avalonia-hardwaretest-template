# Linux mailbox mapping ownership: disconnected work in progress

This receipt owns two actually received descriptors and their native mappings.
It does not receive sockets, authenticate a peer, prove clock epochs, create a
Worker or grant Start/provider access. R15's exact pinned endpoint-pair gate
must precede any unsealed capability transfer. Expected object identities come
from Root's original launch-bound control record, not the offered objects.

Prepare the opaque owner before receiving anything. Its single controller
takes two distinct owned FD slots and invalidates the caller slots before later
validation can fail. Never interpret a wire integer as a received descriptor.
An accidentally repeated descriptor number is kept once and refused, so cleanup
cannot close a later reused slot. Partial setup retains all acquired resources.

Before mapping, F_GET_SEALS proves permanent GROW/SHRINK, then fstat checks exact
original device/inode, regular object and 4096-byte extent. A size sample before
those seals could become stale and cause SIGBUS. F_GETFL requires a genuine O_RDONLY deadline description and
O_RDWR phase description; dup of a writable deadline cannot attenuate access.
FD_CLOEXEC and actual sealing support are required. GROW/SHRINK seals must be
installed before transfer/mapping to keep extents stable while headers are read.
This earlier extent protection is compatible with R13's final sealing order;
it does not prohibit either side's preaccepted writable phase view.

Native maps deadline read-only and phase read/write. Version, roles, startup
identity, frequency, original deadline and reserved bytes are checked against
the immutable expected header. This compares supplied clock data; the actual
original clock/namespace proof is still a separate required bootstrap step.
After native acknowledges its existing writable phase mapping, Root applies
FUTURE_WRITE and SEAL along with GROW/SHRINK. Native's one-use final verification
rechecks identities/access/extents and all four permanent seals before the
controller may consider child creation. A premature verification fails and
cannot be retried into a fresh startup. A successful seal fact alone is never
a Start permission or a continued-liveness promise.

Views are borrowed. Every watchdog/controller/CAS/observer user must join before
close. The controller revokes new borrowing before release and attempts every
map and descriptor independently. It invalidates each slot before unmap/close,
retains exact failed resources including synthetic EINTR, and never retries
potentially reused numbers or addresses. Unknown release prevents destruction.
Historical seal verification is separate from current usable views/release.
The caller must enforce this actual-user join; the receipt is not a mutex or
a substitute for the supervisor lifetime roster.

The whole owning controller role disables pthread cancellation before setup
and keeps it disabled through all resource transitions and disposition writes.
Cooperative preowned IO interrupts replace thread cancellation. Otherwise a
libc close cancellation point could interrupt the invalidated-slot transition.

Native tests exercise valid shared views and final seals, wrong-but-identical
content objects, genuine access/CLOEXEC checks, missing extent guards, final
seals before native mapping, premature seal verification, duplicate descriptor
and actual number reuse, invalid header/extent/type and all partial cleanup.
Separate isolated native processes deny one close with EINTR or one unmap with
EPERM and verify retained unresolved ownership, no retry, and refused destroy.
Those two fixtures intentionally exit with unresolved resources; they never
claim successful resource retirement. The OS ends their dedicated test process.
A separately compiled test-only fstat wrapper reproduces shrink-and-seal after
the old size sample; the corrected validator refuses before that unsafe sample.
The wrapper is absent from the normal binary and production source.

RIGHTS.md describes the separate SCM_RIGHTS receipt and malformed-offer
fixtures. Authenticated cross-process endpoint admission, original-clock
proof, and coordinator integration remain open. The Windows receiver storage
and mapping contracts are documented in MAPPING-WINDOWS.md.

## Parent storage on Linux

The private parent owner prepares two 4096-byte anonymous memfds with
`MFD_ALLOW_SEALING` and close-on-exec. It allocates the full backing range,
seals each extent before reading its identity or mapping it, and initializes
both writable local views before offering any descriptor. It opens its own
deadline object through `/proc/self/fd` to obtain a genuine read-only file
description and verifies its identity, extent, access mode and close-on-exec
flag. Deployments using this code require the local procfs descriptor path and
4096-byte pages. Preparation failures grant no offer and retain actual
descriptor and mapping ownership until close.

The coordinator must establish the original authenticated endpoint-pair ACK
and commit the single offer before borrowing its two descriptor slots. After
the original supervisor acknowledges both received mappings, the coordinator
may request the one-use final seal. The parent attempts both objects and
records separate errors. The supervisor checks both final seal sets again,
and the coordinator must receive that final ACK before sending Start. Closing
the owner requires the actual send and all object users to have joined. A
failed release leaves the relevant obligation unresolved.

The Linux runner covers a real descriptor transfer to the existing receiver,
then verifies both seal sets, denied writes and new writable maps, and
continued use of the original authorized views. The fixture uses a local
connected socket pair with the steps explicitly ordered. Authentication,
original control ACKs and worker launch require integration with the actual
coordinator.
