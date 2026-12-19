# Report worker isolation

Typst compilation, PDF inspection, and PDF rasterization run only in the dedicated, self-contained `HardwareTest.Report.Worker`. The caller copies approved request data or one bounded PDF into a fresh private staging directory, creates a separate output directory, starts the worker with a restricted environment, and waits for an OS-sandbox readiness byte before permitting native processing. Missing workers, unsupported systems, sandbox failures, and resource-limit failures stop the operation before report inputs are processed.

Supported production environments are:

- Linux x64 with Landlock ABI 4 or newer. The parent copies a bounded set of system-managed font files into the private input directory, and the worker allows read/execute access only to its private runtime and read-only staged inputs. Only the fresh output directory is writable. TCP bind and connect are denied by the Landlock ruleset.
- Windows x64 with AppContainer and Job Object support. The launcher creates or opens a dedicated no-capability AppContainer, grants it only the self-contained worker runtime and current staging tree, restricts inherited handles to standard input/output/error, attaches CPU, memory, process-count, and kill-on-close job limits while the process is suspended, and only then resumes it.
- macOS arm64 with the system sandbox API. The helper profile permits its packaged runtime, read-only operating-system runtime libraries, staged input, system fonts, and writes to the fresh output directory. Sandbox setup failure is fatal.

The worker receives no station data path, no station service objects, and no instrument or OpenTAP dependency. Template source, virtual libraries, named inputs, generated PDFs, page counts, page geometry, encoded PNG bytes, and response diagnostics are bounded. The parent enforces wall-clock, CPU, resident-memory, and successful-reap checks; Unix workers also install hard CPU, file-size, core-dump, and 3 GiB address-space limits before signaling readiness.

Managed-runtime reservations are child-only: a 256 MiB GC heap hard limit, 512 MiB GC region range, two effective processors, and two malloc arenas. Diagnostics are disabled and the inherited environment is reduced to runtime, OS, and temporary-directory essentials.

Preview and print callers validate the immutable PNG signature, first IHDR, single-frame structure, response dimensions, page geometry, checked stride, cumulative pixels, and cumulative decoded bytes before entering Avalonia or Skia decoders. Reservations are acquired before decode and released when pages are disposed or decoding fails. Preview replacement is generation-keyed: the active report remains usable while a bounded candidate is decoded, both sets fit inside the process-wide live-image budget, and a failed candidate releases its reservation, bitmaps, and private snapshot without replacing the active preview.

The UI keeps the selected repository path only for ownership, attestation, generation, and byte-hash revalidation. Rendering, saving, printing, and viewer launch use a distinct private snapshot captured when the preview was accepted. Queued saves revalidate after destination selection, queued prints revalidate inside the print worker and immediately before submission, and selection cancellation reaches PDF inspection, print-page rendering, and native work queues.

Font access is deliberately limited to packaged runtime assets and bounded copies from system-managed font locations (`/usr/share/fonts` and `/usr/local/share/fonts` on Linux; system font directories on macOS). Deployments needing other fonts must package or install them in an approved system location; granting a station data directory to the worker is unsupported.
