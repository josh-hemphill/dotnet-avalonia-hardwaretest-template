# Private bootstrap codec and mutual proof: disconnected work in progress

These fixed wire helpers use platform HMAC-SHA256, SHA256 and OS randomness.
They select no process identity, open no socket, transfer no capability and
enable no provider. The complete R14 binding, one-use role claim, original
budget, channel owners and original-control ACK remain required. A stateless
proof verifier deliberately accepts a repeated valid proof; it is not a replay
barrier. A proxy can relay valid proof bytes: connection binding must reject it
before any unsealed descriptor, Start or Worker data.

All integers are little-endian and all extents fixed. Roles are stdin=1,
stdout=2, stderr=3, mailbox=4. Hello is 64 bytes: magic `HWTIOH01` at 0,
uint32 version=1 at 8, uint32 role at 12, startup identity 16 bytes at 16,
and client nonce 32 bytes at 32. Server challenge is 128 bytes: magic
`HWTIOS01`, the same version/role/identity/client nonce, server nonce 32 bytes
at 64 and server MAC 32 bytes at 96. Client proof has identical field offsets
with magic `HWTIOC01` and its separate client MAC at 96. Unknown headers,
versions, roles, identities and zero identity/nonces are refused.

Each MAC signs 104 bytes: a 16-byte domain followed by version, role, startup
identity, client nonce and server nonce (88 bytes). Domains are the exact
ASCII bytes `HWT-IO-SERVER` or `HWT-IO-CLIENT`, then 0x01, 0x00, 0x00. Direction
is separate from the validated wire magic. Neither proof transmits the 32-byte
role secret. The client verifies the server MAC before producing its own.
The final ACK digest is SHA256 of exact hello || challenge || client proof,
320 bytes. Retain those same immutable frames through ACK and endpoint checks.
Public fixed vectors are independently calculated in `tests/auth_vectors.py`
with Python struct/hmac/hashlib and checked against the compiled native output.

Linux uses OpenSSL >=3 EVP one-shot APIs with the default provider explicitly
selected. Before first crypto use the trusted standalone process disables
OpenSSL configuration loading, preventing configuration-based engine/provider
activation. It must contain no earlier third-party OpenSSL user; the full
launcher also needs its verified native asset and environment/loader policy.
The CI fixture installs a null-only provider configuration via OPENSSL_CONF;
successful native vectors verify that this external configuration is ignored.
This adds a system crypto dependency only to the private app supervisor,
never to independently published neutral SDK or calculation packages.

Windows uses CNG one-shot SHA/HMAC algorithm pseudo-handles on supported modern
Windows, without per-call owned algorithm handles. Crypto failure yields a
typed error with original native status and zero valid output spans. Linux
proof comparisons use CRYPTO_memcmp; Windows uses a fixed 32-byte comparison
without a data-dependent early exit. Compiler/source review and actual matching
Windows tests remain required; no timing-side-channel certification is claimed.

Randomness is the actual Linux getrandom syscall with GRND_NONBLOCK and at most
32 attempts, or Windows BCryptGenRandom. There is no entropy fallback or new
startup budget. Even repeated synthetic EINTR returns failure with zero output.
Randomness helpers do not by themselves enforce the original startup deadline;
the preowned bootstrap operation/watchdog must do that independently.

Callers preown valid whole input/output spans. Inputs remain immutable and
disjoint from outputs; the two client outputs must also be disjoint (overlap is
refused). Stack intermediates are erased. Actual role secrets/nonces must be
erased by their owner after all users join and must never enter arguments,
environment, settings or logs. The emitted `VECTOR` lines contain only the
public constant fixture values, not live secrets.

The native tests mutate each byte of hello, challenge and client proof, check
wrong role/startup/key, reflection, changed server nonce, output-zero refusal,
invalid arguments and actual OS RNG. Linux's last fixture denies getrandom
with synthetic EINTR in its own process, proving bounded failure and no fallback.
Windows RNG-failure injection and actual Windows crypto execution are still
unverified. None of these codec tests proves actual TCP/AF_UNIX endpoint pairing,
namespace, ancillary ownership, one-use replay state or authenticated bootstrap.
