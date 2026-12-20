# HardwareTest machine policy v1

Production Operator and Worker processes use one administrator-owned machine policy. Operator settings, files inside the release kit, command-line arguments, and environment variables never select a physical signing backend, native module, module digest, or report signer.

## Protected files

Provision `policy.json` and its independent release-evidence file in the platform machine directory:

- Linux: `/etc/hardwaretest`
- macOS: `/Library/Application Support/HardwareTest`
- Windows: the known `CommonApplicationData\HardwareTest` directory, normally `C:\ProgramData\HardwareTest`

Except for the [two Windows system ancestors](windows-machine-policy.md), every file and ancestor through the volume root must be owned by root, SYSTEM, or Administrators and must deny unprivileged write, rename, and delete access. Links, reparse points, hard-linked authority files, remote/removable filesystems, malformed JSON, duplicate properties, ambiguous paths, absent files, stale generations, expired evidence, and revoked evidence fail closed. The release evidence stays in this protected directory, outside the installation it authenticates.

`policy.json` schema 1 pins the station, canonical installation, operating mode, independent release evidence, signing backend, module root/path/digest, and approved report signers:

```json
{
  "schemaVersion": 1,
  "generation": 42,
  "stationId": "line-3-station-7",
  "mode": "production",
  "installationPath": "/opt/hardwaretest/station",
  "releaseEvidencePath": "/etc/hardwaretest/release-evidence.json",
  "releaseEvidenceSha256": "<64 hexadecimal characters>",
  "signing": {
    "backend": "Pkcs11",
    "moduleRoot": "/usr/lib64/approved-middleware",
    "modulePath": "/usr/lib64/approved-middleware/vendor-pkcs11.so",
    "moduleSha256": "<64 hexadecimal characters>",
    "approvedSignerThumbprints": ["<40-character hexadecimal certificate thumbprint>"]
  }
}
```

Use `Windows` for Personal-store signing or `Disabled` to disable physical signing. Windows and Disabled policies leave module fields empty. Maintenance mode requires Disabled. macOS PKCS#11 remains disabled until HardwareTest can validate the complete nonmutable system-library chain and a deployment-pinned platform signature; Windows Personal-store routing is unaffected.

The independent evidence authenticates the exact Operator/Worker pair and is not copied from the writable kit at runtime:

```json
{
  "schemaVersion": 1,
  "generation": 42,
  "stationId": "line-3-station-7",
  "releaseId": "hardwaretest-2026.12.1",
  "installationPath": "/opt/hardwaretest/station",
  "operatorSha256": "<64 hexadecimal characters>",
  "workerSha256": "<64 hexadecimal characters>",
  "revoked": false,
  "validAfterUtc": "2026-12-01T00:00:00Z",
  "validUntilUtc": "2027-12-01T00:00:00Z"
}
```

Operator and Worker independently locate the fixed machine directory, reopen the protected policy and evidence, validate both executable hashes, and require the same combined policy identity. `StationDeployment.LaunchAsync` performs the same release check before starting Operator and passes only its allowlisted plugin-directory environment value.

## Native module loading

All diagnostics and signing operations reread one policy snapshot. Diagnostics inspect approval without loading native code. Signing retains the validated object through the native open:

- Linux opens every component with no-follow descriptors, verifies root ownership, permissions, one file name, and an allowlisted local filesystem, then copies approved bytes into a sealed `memfd`. The loader receives only `/proc/self/fd/<descriptor>` while the sealed descriptor remains open.
- Windows opens the target and every ancestor without write/delete sharing, rejects reparse points and non-fixed volumes, validates final volume/file identity plus owner and DACL, rechecks identity and digest immediately before loading, and retains all handles through the native open.
- Unsupported stable-loading or trust validation refuses PKCS#11 instead of falling back to an ordinary pathname.

## Migration and paired rollback

1. Install the approved release and native middleware into administrator-controlled local roots. Do not place policy or release evidence inside the kit.
2. Hash the installed Operator, Worker, and module through administrator tooling. Create release evidence and policy with one new generation and a bounded validity interval.
3. Write new files beside their destinations with restrictive ownership and ACL/mode, flush them, then atomically rename the release evidence first and `policy.json` last. The policy rename is the activation point.
4. Remove obsolete signing keys from `settings.json`, service environments, desktop launchers, and command lines. They are ignored, but removal avoids misleading operations records.
5. Launch through the deployment command, inspect **Check signing setup**, then perform the site’s isolated card/signature acceptance procedure.

For rollback, drain the Worker, secure the equipment and preserve new runs, signatures, fences and pending duties. Restore the matching prior release, receipt or offline lock, programs, settings and module together. Issue fresh evidence and a **new, higher** policy generation for those restored files. Activate the new policy last. An older application must remain out of service while it cannot interpret outstanding state. For example, after an interrupted two-program run, resolve the pending duties with the compatible release before switching to a single-program installation. Recover and requalify the station before returning it to production. If the complete set is unavailable, provision a maintenance policy with signing Disabled and keep the station out of production.

## Isolated stations and loose diagnostics

Use `mode` equal to `isolated-nonproduction` only for a provisioned isolated station. Keep `packages.stationMode` equal to `production` for its approved release inventory and set `signing.backend` to `Disabled`. The station still validates both executable hashes, release pins and station identity. Physical operation requires the independent production admission policy. Maintenance homes cannot start deployed stations. Loose mock diagnostics can run without any installed policy or deployment marker. A present but invalid policy is an error in all builds.

### Linux PKCS#11 storage

For Linux PKCS#11, place the policy, release evidence, Operator, Worker and approved module on verified fixed local storage, including each ancestor through the filesystem root. This release supports directly attached PCI NVMe and ATA disks and partitions on ext-family filesystems or XFS. The loader uses each retained descriptor's device number and the [kernel sysfs device index](https://www.kernel.org/doc/html/latest/filesystems/sysfs.html) to check the corresponding disk's [removable flag](https://github.com/torvalds/linux/blob/master/block/genhd.c). Keep the system sysfs view available and trusted.

USB, removable, virtual, layered and unidentified storage, including Btrfs, tmpfs and overlay mounts, are unsupported for this signing path. If a station cannot establish that backing, leave PKCS#11 disabled until an administrator provisions a supported layout and revalidates the release. The independent digest, protected ownership, no-link checks and sealed copy still apply. Other signing backends and non-signing workspace operations keep their existing storage rules.
