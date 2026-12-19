# Machine policy v1 migration and rollback

HardwareTest production package intake and station launch now require one administrator-owned `policy.json`:

- Linux: `/etc/hardwaretest/policy.json`
- macOS: `/Library/Application Support/HardwareTest/policy.json`
- Windows: the known Common Application Data `HardwareTest\policy.json` (normally `C:\ProgramData\HardwareTest\policy.json`)

The file and policy directory must be link-free, owned by root or SYSTEM/Administrators, and not writable, renameable or deletable by ordinary users. Windows policy ACLs must be protected. See [Windows system ancestors and deployment requirements](windows-machine-policy.md). HardwareTest rejects missing, ambiguous, insecure or unknown-schema policy before using an approval.

## Provision

1. From the authenticated release system, record station ID/mode, canonical installation, backend, module path/digest and approved signer identities.
2. Add exact release receipt/archive pins, executable OpenTAP archive pins, offline manifest pins and authoring-stage pins. Each authoring pin binds a release and runtime identifier to the exact build host, Authoring tool, runtime and canonical OpenTAP home inventory digests.
3. Serialize schema version `1`, install it atomically with administrative ownership, then remove the former environment-variable approvals from service definitions and launch scripts.
4. Launch through station deployment. Operator and Worker independently resolve the fixed policy and recheck the canonical installation, module and receipt or persisted offline lock.

Package and offline approvals are fail-closed and re-read for each operation, so removing a pin revokes later imports, checks, installs and starts. Package bytes are bounded and hashed before package metadata is parsed.

A production policy uses this v1 shape; values shown are placeholders produced by the authenticated release system:

```json
{
  "schemaVersion": 1,
  "stationId": "bench-014",
  "generation": 1,
  "mode": "production",
  "installationPath": "/opt/hardwaretest/station",
  "releaseEvidencePath": "/etc/hardwaretest/release-evidence.json",
  "releaseEvidenceSha256": "<approved receipt digest>",
  "signing": { "backend": "disabled" },
  "packages": {
  "schemaVersion": 1,
  "stationId": "bench-014",
  "stationMode": "production",
  "installationDirectory": "/opt/hardwaretest/station",
  "backend": "visa",
  "modulePath": "/opt/hardwaretest/station/modules/backend.so",
  "moduleSha256": "<64 hexadecimal characters>",
  "approvedSigners": ["release-2027"],
  "packagePins": [
    { "sha256": "<archive digest>", "signer": "release-2027", "name": "Approved.Plugin", "version": "1.2.3" }
  ],
  "offlineBundlePins": [
    { "manifestSha256": "<manifest digest>", "signer": "release-2027", "targetOS": "Linux", "targetArchitecture": "x64", "requiredOperatorBuild": "<build identity>" }
  ],
  "releasePins": [
    { "receiptSha256": "<receipt digest>", "releaseSha256": "<release digest>", "runtimeIdentifier": "linux-x64", "signer": "release-2027" }
  ],
  "authoringPins": [
    { "releaseSha256": "<release digest>", "runtimeIdentifier": "linux-x64", "buildHostSha256": "<dotnet host digest>", "toolSha256": "<authoring executable digest>", "runtimeSha256": "<tap runtime digest>", "stageSha256": "<complete staged app inventory digest>", "homeSha256": "<canonical home inventory digest>", "signer": "release-2027" }
  ]
  }
}
```

The protected digest is independent authority: never calculate or copy a pin from the package, bundle, workspace, command line or removable kit during intake.

Generate stageSha256 with MachinePolicyInventory.HashStage over the released app directory, including authoring and all runtime dependencies, before installation. Only the two OpenTAP SessionLogs directories, their immediate plain .txt logs and the corresponding .opentap_recent_logs indexes are excluded. Links are rejected and every dependency is included. Bootstrap and pack must execute on the target RID. Existing pins without this field must be reprovisioned. The example shows package provisioning. Physical operation also requires separately provisioned admission and interlock settings.

The canonical home inventory covers every relative file and directory, file length, SHA-256 digest and executable permission. Production export and staged workspace packing reject any missing, additional or changed entry. A deployment that bootstraps a home needs independently issued entries for both the approved input inventory and approved prepared inventory; bootstrap validates each before publication. Pack independently revalidates release, runtime identifier, build host, Authoring tool, runtime and the prepared inventory before work and before publishing its staged output. Changing any input between those boundaries leaves the destination unpublished.

To migrate an existing production home, stop Authoring and deployment, inventory the exact administrator-reviewed home through the authenticated release process, add its `authoringPins` entry atomically, then restart. Do not infer approval from an unsigned-development label or from the home itself. Removing a development label never promotes that home because its complete inventory must still match a production pin.

## Unsigned authoring isolation

Use WithDevelopmentHome to inspect unsigned inputs during a synchronous offline callback. It destroys the working copy on return or exception and leaves the seed unchanged. Use outer mode maintenance with the nested development policy. A deployed isolated-nonproduction station always requires production package pins.

Unsigned inputs require `stationMode: "authoring-development"`, `authoringDevelopment.allowUnsignedPackages: true`, a separate absolute disposable `homeRoot`, and explicit per-operation API opt-in. Development policy cannot contain production authoring pins. HardwareTest labels each such home, and production routes also require a separately protected exact inventory approval. Removing the label, opt-in or policy does not promote the home; dispose of it and prepare an independently approved production home instead.

## Rollback

Rollback means restoring the prior signed release and its matching prior protected policy as one administrative transaction. Do not restore environment approvals or copy digests from packages/bundles. Stop Operator and Worker first, atomically restore the previous policy, verify its canonical installation/module/receipt pins, then launch the previous installation. Keep newly prepared outputs for investigation; failed preparation never replaces the prior published home or station payload.

## Workspace builds

Provision the release digest and full build-stage inventory on the build host before assembly. Include all package pin arrays and use empty arrays for unused categories. The parent and the released Operator check the pristine image against protected build approvals before version inspection. For final plan validation the parent extracts a second copy of the same pinned release into a temporary sibling directory. This keeps the validation runtime independent of the new program payload. Allow scratch space for this additional copy. The inspection command cannot enter interactive operation, execute a smoke run or start a station. The installed Operator and Worker still require their own installation approval. Remove build approvals when retiring the build host.

A protected build host also checks the pristine release when the recipe supplies an already prepared program directory. Provision a matching authoring pin for its release, target and build-stage inventory before assembly. This route copies the existing approved plan, sidecar and handoff without invoking the package builder. A prepared-program build host with no protected policy retains the original release-lock validation path.
