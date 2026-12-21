# Containers — local CI parity and appliance rails

Podman is the documented path (OCI-compatible; Docker works for build/run). Quadlets over compose. Node.js tasks in [`tools/ci/`](../tools/ci/) are the single source of truth for CI steps — GitHub Actions and a laptop both call them.

Related: [appliance-linux.md](appliance-linux.md) (publish layout), [testing.md](testing.md) (which suite to run).

## Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download) (pinned in `global.json`) for native runs
- [pnpm](https://pnpm.io/installation) for the task runner; the root `packageManager` pins pnpm and `devEngines.runtime` pins Node.js 26
- Optional: [Podman](https://podman.io/) for the Linux matrix / image rails

## Native tasks (Windows or Linux host)

From the repo root, install the locked toolchain once (`pnpm install --frozen-lockfile`):

```bash
pnpm --dir tools/ci run list
pnpm --dir tools/ci run build --rid win-x64          # or linux-x64
pnpm --dir tools/ci run format
pnpm --dir tools/ci run test:arch --rid win-x64
pnpm --dir tools/ci run test:host --rid win-x64
pnpm --dir tools/ci run test:vm --rid win-x64
pnpm --dir tools/ci run test:e2e --rid win-x64
pnpm --dir tools/ci run coverage --rid win-x64
pnpm --dir tools/ci run audit
pnpm --dir tools/ci run publish --rid win-x64
pnpm --dir tools/ci run verify --rid win-x64
pnpm --dir tools/ci run all --rid win-x64            # full host matrix
```

The `.ts` scripts run directly with Node 26’s unflagged type stripping: `pnpm exec node tools/ci/main.ts list`. pnpm downloads and verifies the exact Node runtime from `pnpm-lock.yaml`; no TypeScript transpiler or application JavaScript dependencies are needed. Keep scripts in erasable TypeScript (no enums or parameter properties), use explicit `.ts` import extensions, and use `import type` for type-only imports. Node strips types without type-checking.

RID defaults to the host (`win-x64` on Windows, `linux-x64` on Linux x64). Coverage floors live in TypeScript (`tools/ci/lib/coverage.ts`); there is no Python dependency.

Unit tests for the coverage port and task catalog:

```bash
pnpm --dir tools/ci run test
```

### Central toolchain and dependency versions

The root `package.json` owns the pnpm and Node pins. Run scripts through `pnpm` so they use the managed runtime, regardless of the system Node version. After changing a pin, run `pnpm install` and commit the updated `pnpm-lock.yaml`; CI installs with `--frozen-lockfile`.

`pnpm-workspace.yaml` includes `tools/ci` and enables strict catalogs. Add future registry dependencies with `pnpm --filter hardwaretest-ci add --save-catalog <package>`: versions live in the root catalog and package manifests use `catalog:` references. The catalog is empty today because the scripts use Node built-ins. .NET versions remain centralized in `Directory.Packages.props`.

### Platform honesty

| Surface | Windows host | Linux container / ubuntu CI |
| --- | --- | --- |
| `build` / `test:arch` / `test:host` / `test:vm` / `publish` / `audit` / `coverage` | Required | Required (`linux-x64`) |
| `test:e2e` (Avalonia headless) | Required | **Advisory** (`E2E smoke (advisory on Linux)` + `continue-on-error`) |
| Event Log sink, `win-x64` TypstInterop, WinExe | Covered | Not testable |

## CI image (`Containerfile.ci`) and `tools/local-ci.py`

Base: .NET 10.0.302 SDK (noble amd64), **pinned by digest**. Adds Node.js, pnpm, Python 3, `libssl-dev`, and fontconfig/Skia-ish deps for headless Avalonia, non-root `ciuser`, NuGet cache under `/home/ciuser/.nuget/packages`.

You can run any Linux CI suite locally inside that OCI container via [`tools/local-ci.py`](../tools/local-ci.py) (auto-detects Podman or Docker, handles git worktrees, and persists NuGet/pnpm caches in the `hardwaretest-ci-cache` volume):

```bash
python3 tools/local-ci.py --list
python3 tools/local-ci.py pr            # all 4 Linux PR suites (quality, vm, ui, host)
python3 tools/local-ci.py host          # Authoring.Tests + native Linux worker-supervisor
python3 tools/local-ci.py vm            # ViewModels, core host, and architecture tests
python3 tools/local-ci.py ui            # Authoring UI + advisory Linux E2E
python3 tools/local-ci.py quality       # format, audit, coverage, tools/ci and local-ci tests
python3 tools/local-ci.py publish       # linux-x64 publish + verify
python3 tools/local-ci.py report-worker # PDF report worker verification + report tests
python3 tools/local-ci.py release       # linux-x64 release bundle verification
python3 tools/local-ci.py shell         # interactive bash shell in the CI container
```

Direct `podman run` invocation remains supported:

```bash
podman build -t localhost/hardwaretest-ci:latest -f Containerfile.ci .
podman run --rm \
  -v "$PWD":/src:Z \
  -v hardwaretest-nuget:/home/ciuser/.nuget/packages:Z \
  -w /src \
  localhost/hardwaretest-ci:latest \
  pnpm --dir tools/ci run all --rid linux-x64
```

`verify` inside that run asserts `--version` and `--print-config` (DataDirectory overlay provenance) against the published `linux-x64` binary.

### Local Windows CI via dedicated `ghcr.io/dockur/windows` KVM container

On Linux hosts with `/dev/kvm`, [`tools/local-ci.py`](../tools/local-ci.py) can run the Windows CI suites inside a dedicated, project-isolated `ghcr.io/dockur/windows` container (`hardwaretest-ci-windows`, storage volume `hardwaretest-ci-windows-storage`, ports `2223`/`8008`/`3391` so it does not collide with `WinApps` or other project VMs):

```bash
python3 tools/local-ci.py win-up                                         # boots dedicated VM & auto-provisions toolchain via /oem
python3 tools/local-ci.py win-status                                     # inspect container state
python3 tools/local-ci.py --target windows windows                       # core build, VM, core host, arch, native-windows MSVC check
python3 tools/local-ci.py --target windows windows-e2e                   # blocking Windows E2E tests
python3 tools/local-ci.py --target windows windows-ui                    # Windows Authoring UI tests
python3 tools/local-ci.py --target windows windows-authoring --authoring-group workflows
python3 tools/local-ci.py --target windows publish                       # win-x64 publish + verify
python3 tools/local-ci.py --target windows report-worker                 # win-x64 PDF report worker + report tests
python3 tools/local-ci.py --target windows release                       # win-x64 release bundle verification
python3 tools/local-ci.py win-down                                       # stops container (preserves storage volume)
```

## NuGet lockfiles

Each project has a committed `packages.lock.json`. `Directory.Build.props` sets `RestorePackagesWithLockFile=true` and `RestoreLockedMode=true` when `CI` is set, so GitHub Actions restore cannot float.

To refresh locks after a package bump (CI **unset**):

```bash
env -u CI dotnet restore dirs.proj --force-evaluate
env -u CI dotnet restore tools/gen-sample-plan/gen-sample-plan.csproj --force-evaluate
```

Commit every updated `packages.lock.json` in the same change as the package version bump.

`.dockerignore` keeps `bin/`, `obj/`, `artifacts/`, tests results, and crash dossiers out of image build contexts.

## Quadlets (`deploy/quadlets/`)

| Unit | Role |
| --- | --- |
| `hardwaretest-ci.container` + `hardwaretest-nuget.volume` | One-shot Linux CI matrix |
| `hardwaretest-appliance.container` + `hardwaretest-appliance-data.volume` | Placeholder only — no kiosk, no baked app |

User install sketch:

```bash
mkdir -p ~/.config/containers/systemd
cp deploy/quadlets/hardwaretest-ci.container \
   deploy/quadlets/hardwaretest-nuget.volume \
   ~/.config/containers/systemd/
# Edit the Volume= bind in hardwaretest-ci.container to your checkout path.
systemctl --user daemon-reload
systemctl --user start hardwaretest-ci.service
```

`podman kube play` against a generated pod YAML is optional; prefer the quadlet units or the plain `podman run` above. If your Podman is too old for Quadlet, use `podman run` (compose is a last resort and is not checked in).

## Appliance stub (`Containerfile.appliance`)

Rails for the future sealed image: directory layout comments, `HARDWARETEST_DATA_DIRECTORY`, stub CMD. **Not published** to a registry. Build locally to prove the file stays valid:

```bash
podman build -t localhost/hardwaretest-appliance:stub -f Containerfile.appliance .
podman run --rm localhost/hardwaretest-appliance:stub
```

Product layout and publish flags: [appliance-linux.md](appliance-linux.md). No `session/` resume file exists — operator session state is in-process only.

## GitHub Actions and `staging` → `latest` promotion

[`.github/workflows/ci.yml`](../.github/workflows/ci.yml) is a thin runner over the Node.js tasks, split into two PR tiers so rapid iteration is not blocked by Windows/macOS runner queues:

- **Development PRs targeting `staging`:** run the four Linux suites (`host`, `ui`, `vm`, `quality`) and cancel superseded in-progress runs automatically. The heavier Windows matrix (`windows`, `windows-e2e`, `windows-ui`, `windows-authoring-*`, `native-windows`), `publish-win`/`publish-linux`, `report-worker` (3 OSes), and [`release.yml`](../.github/workflows/release.yml) are deferred.
- **Promotion PRs targeting `latest`** (e.g., `staging` → `latest`), **`push` to `latest`**, nightly **`schedule`**, and **`workflow_dispatch`** automatically run the full cross-OS matrix, publish verification, `report-worker`, and release bundle workflows.
- Add the **`ci-full`** label to any PR targeting `staging` to opt into the full matrix early before promotion.

Workflow invariants:
- **windows-latest** — primary shipping matrix (`win-x64`), including required E2E and coverage on full runs.
- **ubuntu-latest** — `linux-x64` build / host / VM / arch / coverage / publish / verify; E2E is **advisory** (step name says so; `continue-on-error`).
- Actions are pinned by commit SHA. Workflow default token is `contents: read`; artifact-upload jobs add `actions: write`. Jobs have `timeout-minutes` and PR concurrency cancel-in-progress.
- Publish artifacts retain self-contained outputs for demo pulls.
- Format is a Node.js catalog task (`main.ts format`); both jobs assert the same catalog and dump expected/actual on drift.
- `setup-dotnet` pins `global.json` (`10.0.302`). Artifact uploads fail if publish output is missing.
- A catalog assert step fails if a Node.js task is renamed without updating the workflow.
- `audit` fails the job when `dotnet list package --vulnerable --include-transitive` reports known vulns.
