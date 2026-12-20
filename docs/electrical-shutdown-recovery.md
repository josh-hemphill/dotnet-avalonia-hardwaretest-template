# Recover a station after an unverified electrical shutdown

A pending electrical inspection blocks new attempts. It means the software cannot confirm every required shutdown action. Treat the equipment state as unknown, even if some actions show a verified result or the test itself passed. A process exit, a stop request and a signature cannot establish electrical isolation. Follow the station's approved isolation and independent verification procedure. Keep the station out of production until qualified personnel have completed that procedure.

Operator can display a pending electrical inspection and record a supervisor's clearance. Automatic shutdown is available only in the isolated worker test fixture. No production instrument is enrolled. Choosing simulation in Settings does not enable enrollment.

## What the worker simulation verifies

The fixture enrolls only simulated Keysight E3631A supplies on output 1. It records the shutdown duty before the plan opens its instruments. The worker retains each connection until ordinary requests drain. After a matching watchdog acknowledgement, the worker can disable the output once and read its state before releasing the connection. An ordinary shutdown that already disabled the output counts toward the same attempt.

The entire group shares at most four seconds or half the worker stop timeout, whichever is shorter. Earlier stop requests shorten the remaining time. The worker never clears, reopens or retries a failed supply to obtain a positive result. It tries other independent supplies while time remains. A missed acknowledgement, an unverified output or an uncertain release leaves the duty pending.

The simulated checks exercise ownership and timing. Before considering real equipment, separately qualify the station configuration, interlocks, independent verification and recovery procedure under supervision. No setting in this release enables that use.

## Prepare the supervisor policy

The administrator of a standalone installation grants electrical clearance separately from cable restoration and serial recovery. Set `HARDWARETEST_ELECTRICAL_SUPERVISOR_CERT_SHA256` in the protected Operator launch environment. Use up to 64 SHA-256 fingerprints of the DER-encoded supervisor signing certificates. Each entry has 64 hexadecimal digits without punctuation. Separate entries with a comma or semicolon. Every certificate must also satisfy the [signing policy](windows-smart-card-signing-validation.md). Test with an approved badge and a rejected one. A simulated badge, presence alone or a routine restoration waiver cannot clear an electrical duty.

Drain the station and restart Operator and its workers to change or revoke authority. The verified `HardwareTest.Deploy launch` environment strips these overrides. That profile cannot sign electrical clearances. Keep a blocked installation isolated and contact the station administrator. Preserve the station data and use its approved recovery deployment.

## Review the station

1. Open **Settings → Electrical shutdown**. Choose **Refresh electrical checklist** after any change. Check the station, run, attempt, plan hash and every endpoint against the equipment in front of you.
2. Have an authorized supervisor independently verify every listed action under the approved station procedure. If an action cannot be confirmed, the record is damaged or equipment is missing, leave the station blocked and escalate.
3. Record the inspection result and reason. Confirm the inspection and choose **Sign electrical inspection** with the approved supervisor badge. If refused, refresh and recheck the entire list before retrying. The badge PIN stays out of saved station settings.
4. Check for outstanding physical restoration and serial recovery notices separately. Repeat the applicable production station health checks before use. Historical health records remain available for inspection. Training qualifications are separate.

## Preserve the recovery evidence

The electrical duty lives under `physical-restoration` so earlier releases also refuse to start with an unresolved record. The `electrical-shutdown-audit` directory holds individual results and inspection evidence. A receipt can survive an interrupted clearance. The pending duty remains authoritative until clearance completes. Preserve both directories, station health data and all other fences during backup, migration and rollback. Never remove or rename a duty to unblock a station.

If Settings reports that recording was interrupted, the checklist shows only completed results. A positive result for an individual output does not clear the inspection. The worker may have lost contact during release. Verify every listed output independently, including those with a recorded result. Settings refreshes production readiness after each clearance attempt, including a partial failure. Training qualifications remain separate.

During removal, the software first records the outcome and then moves the pending duty to another blocking name in the same folder. Both names require inspection. Only after that move completes does it delete the record. If storage fails, or power loss restores the pending name, keep the station isolated and refresh the checklist. Repeat the independent inspection before clearance. Never delete or rename either file by hand. If the checklist cannot load, keep the station isolated and contact station support.

## Roll back

Drain Operator and its workers. Keep the station blocked while any duty remains unresolved. Resolve it with the matching tools under the station procedure before returning to an older build. Preserve the full data directory, use matched application and worker versions and repeat qualification before production.
