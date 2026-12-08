# Windows exact-child backend: source under review

`worker_child_windows.c` is a private backend for the proposed **standalone native
supervisor**, not a DLL loaded into the managed Host. It is not yet integrated
or qualified. Physical instrument access remains disabled. This is only the
creation/termination/exit/stream ownership primitive; it does not implement
the supervisor protocol, enrollment, section bootstrap, deadlines or pumps.

The native controller preallocates an opaque receipt, prepares three explicit
inherited pipe endpoints and the process attribute list, then calls
`CreateProcessW` with an absolute application path, explicit mutable command
line, explicit environment, directory, suspended creation and an exact handle
inheritance list. The successful OS call writes its process and thread handles
directly into that prepared owner. Neither process handle is exposed. There
is no PID lookup, `OpenProcess`, kill-tree fallback or managed launcher.

Bootstrap prerequisites, including section access verification, must hold
**before creation**. Suspended creation is an additional ownership fence, not
permission to defer those prerequisites. Resume uses the retained original
thread handle once. Failure after creation retains the suspended/live process
and requires separate exact termination/observation. A successful termination
call is not an exit observation. Only `WAIT_OBJECT_0` on the original process
handle confirms exit; `GetExitCodeProcess` alone cannot, including exit 259.
Status retrieval failure does not erase a separately confirmed exit.

One controller owns mutable state. The separately preowned termination actor
can use only the immutable creation handle after synchronized publication.
All actual native calls and pumps join before final close. Pipe handles are
borrowed; only their owner closes them. Hard input shutdown is separate from
ordinary admission cut. Failed closes invalidate local slots and retain unknown
obligations; they are never retried against potentially reused handle values.
Unknown creation output prevents favorable close/destruction. All child
creation in this isolated supervisor must be serialized to protect temporary
inheritance, and every other native resource must be noninheritable.

The Windows-only check records MSVC `/Bv` identity and tool paths, builds with
warnings as errors, static CRT, control
flow guard, ASLR and DEP, and checks numeric PE machine/optional-header/protection
fields on both actual binaries before executing ten
native process fixtures. It checks unused/invalid/one-use launch, byte-exact IO,
graceful and forced exit, suspended-child termination, independent target
identity, no-child image failure, exit 259, an unrelated inheritable event,
explicit input shutdown, and missing parent standard handles. A separate
positive/negative consumer verifies opaque direct field access. A separately
identified test-only build also executes all ten ordinary cases and five fault
cases: indeterminate failed pipe outputs, retained failed heap free, actual
protected-handle close failure, failed resume after birth, and status-query
failure after positive exact exit. Fault hooks are statically compiled only in
that separately hashed fixture; production has no runtime hook or callback.
The actual
Windows receipt and intended compiler diagnostic are required; parsing these
sources on Linux does not qualify Windows behavior.

Fixture containment uses a preowned unnamed noninherited kill-on-close job,
assigned before any fixture child exists. It is confined to test code and
contains children if the fixture exits or its runner times out. It is not a
production containment or drain receipt. Production job policy, remaining
partial OS failure coverage, concurrent native controller/termination
joins, parent section bootstrap, clean deployment and full supervisor tests
remain outstanding. Full H2 and Windows/.NET 8/.NET 10 integration are separate
mandatory gates.
