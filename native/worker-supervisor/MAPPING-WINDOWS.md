# Windows mailbox mapping receipt

The local owner takes two established handle slots. It never consumes numeric
values from a control message. Production callers must establish the R15 original
launch, endpoint pairing, role, kernel object equality, and controlled transfer
first. The parent and supervisor control paths will supply those facts. Current
fixtures exercise local kernel handle and mapping behavior.

Preparation requires a 4096-byte page and resolves `NtQueryObject` from the
already-loaded system `ntdll.dll`. The owner uses the public basic information
structure. A successful query with the exact returned size is required for both
handles. The required handle masks are `SECTION_MAP_READ` for deadline and
`SECTION_MAP_READ | SECTION_MAP_WRITE` for phase. Flags for inheritance and
protect-from-close must be absent. Mapping a view without a query cannot establish
the complete granted mask.

The deadline view uses `FILE_MAP_READ` and the phase view uses `FILE_MAP_WRITE`.
Check the accessible span, committed mapped state, actual protection, role, and
mailbox header. The accessible span and header do not establish the identity or
maximum size of a section. The original fixed-size pagefile section and an exact
kernel handle comparison establish those properties through the Root transfer.

One controller owns receipt mutations. Once it adopts each actual handle, it
invalidates the caller slots and retains partial acquisitions when later checks
fail. A repeated numeric handle contributes one obligation and refuses setup.
All actual borrowers join before cleanup. Each view and handle has an independent
one-time release attempt. Unknown release retains the exact resource and error and
prevents successful destruction.

The Windows runner is set up to execute actual local equality, access, handle
flags, deadline write and both executable view denials, partial partner ownership,
and header fixtures. A separate test executable injects missing, failing and short
query results and first or second map failure. Its final case denies one unmap
and one close, verifies independent sibling release and no retry, then exits
with the two unresolved resources. The ordinary executable uses the platform
calls directly. Cross-process transfer from the original managed launch, its
acknowledgments, and production Worker admission require further execution evidence.
