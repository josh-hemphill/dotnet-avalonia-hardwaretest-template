# Connected endpoint facts: disconnected work in progress

These private helpers query a pinned connected socket and copy canonical kernel
local/peer endpoints. They create no socket, send no descriptor or Start, and
grant no ordinary or provider authority. A native target is still its creation
pidfd/HANDLE. This is a component of R14, not complete authenticated bootstrap.

TCP is IPv4 127.0.0.1 only with real nonzero local/peer ports, stream type and
TCP protocol. Canonical endpoint bytes are the four network-address bytes then
the two network-port bytes. Linux additionally supports AF_UNIX SOCK_SEQPACKET
with both names explicitly bound: exact 35-byte sockaddr (family bytes plus
zero and 32 arbitrary binary name bytes). Short, unnamed, pathname, wrong-family,
wrong-type and extended/truncated abstract addresses are refused. No printable
address/UTF8/pathname roundtrip can change those bytes. Unused array tails are
zero. Struct layout/padding is never a wire format; control must encode explicit
fields and lengths.

Linux captures actual SO_NETNS_COOKIE from the connected socket. The native
pair must match Root's original retained pair cookie, so a well-shaped name in
a different socket network namespace cannot satisfy equality. This option and
the selected namespace policy must actually work on the supported deployment;
upstream baseline is Linux 5.14, or an explicitly qualified backport, with
matching headers and actual option support. Linux 5.9 applies only to the child
primitive. There is no PID/path-based namespace fallback. Windows marks this Linux-only
field N/A with zero and accepts only TCP. These are socket namespace facts, not
proof that arbitrary process code never changes its own namespace later.

Root compares its local endpoint to native's peer and its peer to native's
local, plus exact type, namespace and lengths. Local and peer endpoints must be
distinct; a TCP self-connection cannot become a paired role. Native supplies its actual pair
over the original launch-bound control channel together with startup, role and
the authenticated transcript digest. Network-supplied endpoint claims cannot
stand in for that record. The same actual socket must stay pinned across
capture, accepted ACK, sendmsg/section bootstrap, seals and Start. Never query a
mutable current socket or close/reopen a numeric descriptor during that handoff.

These functions check connected facts; they cannot infer a listener's original
bind policy from an accepted connection. The caller must create loopback-only
exclusive listeners/clients before bind/connect, retain all originating leases,
and prove that creation policy separately. Windows uses SO_EXCLUSIVEADDRUSE;
Linux forbids SO_REUSEADDR/SO_REUSEPORT. R14 keeps both uniquely bound abstract
name leases. All OS queries happen outside Root's short gate; only already
prepared immutable records may be admitted at that gate. Header validation and
struct comparison alone are not an enrollment authority.

The native fixture creates actual exclusively bound TCP pairs, verifies direct
reversed equality, malformed facts, unconnected refusal and replacement-bind
failure even when the rival requests address reuse (and Linux port reuse).
A keyless byte proxy relays genuine mutually valid HMAC frames through
two real pairs; both sides produce the same transcript digest but endpoint
comparison rejects the distinct sockets. Linux also uses real fresh binary
abstract listeners/clients, validates raw names and namespace cookies, refuses
unnamed/wrong-type endpoints, and verifies that both leased names cannot be
rebound. These are local native socket facts. The fixture has no production
capability-send API, so it does not claim the required final zero-SCM/Start
admission proof. Cross-process Root/native ownership, extra-ancillary rejection,
actual transfer/seal/ACK gate, delayed ACK under the original deadline, OS error
injection, Windows execution and final H2 remain open.
