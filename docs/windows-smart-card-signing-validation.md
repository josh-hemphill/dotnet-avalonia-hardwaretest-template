# Windows smart-card signing acceptance

Automated tests use synthetic certificates and injected Win32/cryptographic seams. They verify RSA, P-256 and P-384 embedded PDF signatures, one actual signature callback per operation, provider routing, cancellation/resource lifetime, native ABI arguments, CSP RSA byte reversal, and failure classification. They do not prove ActivClient/OpenSC, a real smart card, or native PIN UI behavior. The following manual acceptance checks remain unrun.

## PIV 9C profile preflight

Use this check for both Windows and PKCS#11 before deploying report signing or **Settings → Physical restoration**. Inspect the public PIV 9C leaf certificate with the site's certificate viewer. Compare Key Usage (KU) and Extended Key Usage (EKU) separately, even on a pinned badge. Content Commitment is also called Non Repudiation.

| Key Usage | Extended Key Usage | Usage decision |
| --- | --- | --- |
| Missing or lacks both signing bits | Any, including document signing | Reject |
| Digital Signature, Content Commitment or both | Extension absent | Eligible |
| Either signing bit | Includes IETF document signing (`1.3.6.1.5.5.7.3.36`) or Microsoft document signing (`1.3.6.1.4.1.311.10.3.12`) | Eligible, including mixed lists |
| Either signing bit | Includes anyExtendedKeyUsage (`2.5.29.37.0`) | Eligible |
| Either signing bit | Only emailProtection (`1.3.6.1.5.5.7.3.4`), clientAuth (`1.3.6.1.5.5.7.3.2`), both, or any other list without a permitted usage | Reject even when pinned |

An eligible leaf must match the captured badge, be within its validity period and pass the remaining certificate and provider checks. CA certificates, malformed usage and duplicate extensions fail. Verify the station clock and site trust policy. Approve each intended operation separately.

- For PDF certification, pin the leaf's SHA-1 thumbprint in machine policy v1 `approvedSignerThumbprints`.
- For [physical restoration](adapting.md#physical-restoration-after-a-handoff), authorize the SHA-256 digest of the DER leaf under the supervisor or applicable routine action policy. A report pin grants no clearance authority.

If the extended usage error appears, compare the OIDs above and ask the site credential issuer for an approved signing profile. A different backend or another pin cannot fix the same leaf. Keep outstanding actions pending until an authorized signer verifies the fixture and signs. A signing policy rejection leaves prior issued reports intact and cannot silently fall back to presence.

On an isolated station with the intended middleware, test each deployed backend with a site-approved test badge. Certify a test report and verify its signature. Exercise a test handoff, restore the fixture, sign the exact checklist entry and verify its audit receipt. Repeat with an incompatible test leaf authorized for both operations. Confirm there is no new issuance or clearance and the action still blocks runs. Finish with a qualified signer before returning the station to service.

## Manual provider checks

1. Install the reader driver and ActivClient or OpenSC matching the process architecture. Use a dedicated test card whose captured PIV 9C certificate appears exactly once in the current user's Personal store. Retain unrelated certificates to confirm selection does not prompt for another card. Do not record card identifiers or PINs in diagnostics.
2. Select the Windows physical signing backend and certify a synthetic report. Confirm the middleware PIN dialog belongs to the application window, the application PIN overlay is absent, the private key remains on the card, and only one signature is requested. Independently verify the embedded PDF signature and certificate binding in a PDF verifier.
3. Repeat for supported RSA CSP `AT_SIGNATURE`/`AT_KEYEXCHANGE`, RSA KSP, ECDSA P-256 KSP, and ECDSA P-384 KSP cards. Windows RSA key technology follows the returned key specification, not the certificate's RSA algorithm. Unsupported provider/curve cases must fail safely.
4. With administrator-approved test cards, exercise wrong PIN, locked PIN, native Cancel, removal during signing, and mismatched reader/certificate. Confirm no automatic retry, PKCS#11 fallback, issuance commit, or replacement of an existing issued report. Do not intentionally lock a production credential.
5. Cancel the application flow while a native PIN dialog is open. Confirm new presence/signing requests remain gated until the native operation returns, and cancellation leaves working/issued reports unchanged. After dismissal, verify the next card operation succeeds without retained handles.
6. Activate machine policy selecting Pkcs11 with a valid protected module root/path/digest. Confirm PKCS#11 is authoritative. Activate a mismatched policy generation or digest and confirm the configuration failure does not open Windows PIN UI or invoke the native loader. Exercise Windows and Pkcs11 policies separately. Change operator settings while a prepared session is open and confirm they cannot retarget the selected provider.
7. Run the setup diagnostic with and without middleware/store access. Confirm it shows only configuration/store availability and never opens a PIN dialog or requests a private key. Check headless composition rejects Windows interactive signing before acquisition.

8. On an isolated station, exercise approved test leaves before, at and after the validity boundaries, including expiry while the PIN prompt is open. Check both providers reject missing or unsuitable Key Usage, authentication-only EKU and CA certificates. Confirm the first rejection precedes any PIN request for a leaf already invalid at preparation. Check a delayed failure leaves the prior issued revision intact.
9. Compare the proof text in the issued status and certification PDFs with the actual bytes. Check full-document signature coverage independently, then evaluate chain, revocation and time under site policy. Exercise unsigned previews, presence and detached mock examples separately. Never treat a successful synthetic integrity check as physical signer trust.

Native contracts follow Microsoft documentation: [CryptAcquireCertificatePrivateKey](https://learn.microsoft.com/en-us/windows/win32/api/wincrypt/nf-wincrypt-cryptacquirecertificateprivatekey), [key storage properties](https://learn.microsoft.com/en-us/windows/win32/seccng/key-storage-property-identifiers), [CryptGetProvParam](https://learn.microsoft.com/en-us/windows/win32/api/wincrypt/nf-wincrypt-cryptgetprovparam), and [NCryptSignHash](https://learn.microsoft.com/en-us/windows/win32/api/ncrypt/nf-ncrypt-ncryptsignhash). Acquisition uses `PREFER_NCRYPT | COMPARE_KEY | WINDOW_HANDLE`, with the address of the HWND, without SILENT/CACHE. Returned key ownership follows `callerFree`; a borrowed key keeps its original certificate context alive. The provider reference returned by `NCRYPT_PROVIDER_HANDLE_PROPERTY` is separately released per the documented property contract. CNG uses one known-size signature buffer, SHA256 PKCS#1 padding for RSA and no padding for ECC; CSP uses SHA256/HP_HASHVAL and reverses its little-endian RSA signature. ECDSA native fixed-width P1363 values are converted to DER for PDF signatures.
