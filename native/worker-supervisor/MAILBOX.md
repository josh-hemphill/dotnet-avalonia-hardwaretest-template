# Shared startup/deadline ABI: disconnected work in progress

This private x64 little-endian ABI implements the R13 one-shot startup cause
and independently readable Root retirement deadline. It is not yet connected to
the supervisor, managed Root, control protocol or any provider. It creates no
process, opens no hardware and grants no ordinary or cleanup authority.

Two distinct 4096-byte mapping objects have fixed versioned headers. Deadline
magic is `HWTDE01\0`, phase magic `HWTPH01\0`. Both store version (uint32 at 8),
extent (uint32 at 12), exact 16 startup identity bytes at 16, and shared clock
frequency (uint64 at 32). Deadline stores immutable original startup timestamp
(int64 at 40), earliest retirement (aligned int64 at 64, initially INT64_MAX),
and permanent ordinary cut (uint64 at 72, zero or one). Phase stores its single
aligned uint64 cause at 64. All reserved bytes are zero. Each field/extent has a
compile-time assertion and an executable little-endian golden-byte oracle.

Only Pending can transition: Root can win Ready, RootTimeout, RootCancelled,
RootOrdinaryCut or RootOwnershipUnknown; native can win NativeStartupExpired,
NativeExactExit, NativeSetupFailure, NativeTransportLoss or NativeControlLoss.
Cause and decision are the same CAS, so a terminal decision never precedes its
cause data. An invalid actor/cause or corrupt value fails closed. This is only
the atomic arbitration primitive: Root must still make its fresh final time,
source, actual-task and exact-binding checks at its gate before its Ready CAS.
The generic commit refuses native expiry; only the checked expiry API can
attempt it after the original
deadline. A prior Ready wins against a stale Pending observation. Native exact
exit/setup revocation must occur before event publication. Terminal Ready is a
historical commitment, not continued liveness or permission to ignore a later
retirement deadline. The result carries a separate `won` fact: observing the
same prior Ready/cause cannot authorize a replayed commitment. A valid terminal
cause remains observable after later cut/retirement, always with `won=false`.
Invalid dynamic fields refuse Ready, and a still-Pending phase cannot become
Ready after any already-accepted retirement/cut.

Root serializes retirement stores at its existing short gate. Earlier values
only tighten, and cut cannot be cleared. INT64_MAX is exclusively the unarmed
sentinel, so a submitted deadline must be positive and less than INT64_MAX.
Acquire-load cut before deadline: observing cut must also observe the finite
budget release-published before it. Before publishing a first cut, its
caller must attempt the corresponding Pending prohibition CAS. This helper
does not construct a new grace or interpret a cut as hard stdin shutdown.
Native only reads that page. The snapshot samples independent monotone fields;
it is not a multi-field atomic transaction or a future-validity certificate.

Linux uses aligned always-lock-free acquire/release atomic instructions.
Windows uses aligned x64 reads plus an acquire fence for the read-only mapping
and Interlocked operations for writable phase/Root stores. An Interlocked RMW
must never be used to load the read-only deadline page. The platform fixture
actually maps the native deadline read-only and exercises these reads.

Pointer/header checks do not authenticate the backing object, permissions,
process, clock epoch or seal state. Those are mandatory R13 bootstrap/ownership
checks before a view is admitted. Callers must supply valid, fully retained
mapping spans, must not initialize a live page, and must join every reader
before unmapping. Native has no Root-page mutation role. The native initializer
and Root actor/stores in this testable ABI are interop oracles for the future
managed implementation; no protocol command may invoke them as authority.

The Linux platform fixture uses two anonymous memfds, genuine O_RDONLY
deadline reopening, pre-seal writable views, and final GROW/SHRINK/FUTURE_WRITE/
SEAL. Actual same-object pwrite, shrink/grow, new shared writable mapping and
ordinary path reopening mutations are denied while retained Root/native maps
remain usable; private COW does not alter the shared phase. Windows fixtures
use unnamed sections and an attenuated noninherited read-only duplicate, with
new writable mapping denied through it. These are actual local native memory
checks, not authenticated descriptor transfer, cross-process HANDLE provenance
or complete supervisor proof. Both-OS compiled results, original monotonic
epoch validation, syscall/policy failures, capability transfer ownership,
controller integration and final H2 remain required.
