# HardwareTest.Reporting.Pdf

Render Typst reports and vector waveform figures, or verify an embedded HardwareTest PAdES certification, from a .NET 10 tool. The package has no dependency on HardwareTest Core, VISA, OpenTAP, Avalonia, or a smart-card provider.

Use a concrete runtime identifier such as `linux-x64` or `win-x64` when restoring and publishing a program that renders Typst. NuGet resolves the matching Typst native engine and copies the self-contained report worker to `report-worker/<rid>/`. Report operations fail closed if that worker or its OS sandbox is unavailable; the package never reuses the caller as a native worker. Restore the pinned packages from an approved feed when building offline and keep the complete worker directory with the application.

For example, add the exact released or source-built package to a .NET 10 application. Set `PDF_VERSION` to the version on the approved feed and `RID` to the target platform.

```sh
dotnet add package HardwareTest.Reporting.Pdf --version "[$PDF_VERSION]" --no-restore
dotnet restore -r "$RID" --configfile /approved/NuGet.Config
dotnet publish -c Release -r "$RID" --no-restore
```

```csharp
using HardwareTest.Reporting.Pdf;

using var renderer = new TypstPdfRenderer();
var pdf = renderer.Compile(new TypstReportAssets("Hello from Typst.", new Dictionary<string, byte[]>()));
File.WriteAllBytes("report.pdf", pdf);
```

`TypstReportAssets.Load` resolves a built-in template and its bundled `lib/` tree. Pass the station data directory to apply its `reports/` overrides. A caller can also provide its own source and virtual files. `WaveformFigure` renders an inspection figure from traces, axes, and bounds.

`PadesSignature.TryVerify` validates the complete PDF against an expected certificate thumbprint. It verifies the HardwareTest certification profile and file integrity. The caller supplies the signer identity it trusts and applies its own certificate trust policy. `ReportAttestationService` resolves that identity from the station-managed `ApprovedReportSignerThumbprints` allowlist; the thumbprint persisted beside a run is audit metadata, not its trust anchor.

Build each supported worker before packing the NuGet package:

```sh
for RID in linux-x64 win-x64 osx-arm64; do
  dotnet publish src/HardwareTest.Report.Worker -c Release -r "$RID" -p:PublishSelfContained=true -o "<worker-root>/$RID"
done
dotnet pack src/HardwareTest.Reporting.Pdf -c Release -r linux-x64 -p:ReportWorkerPublishRoot=<worker-root>/ -o <feed>
```

The standard Operator and AdvancedProcedure Runner publish the same worker automatically. The in-repo reporting integration connects the renderer to run storage, evidence policy, and smart-card providers. Source-based Operator hosts can register that integration alongside `AddHardwareTestCore` with `AddHardwareTestReporting`.

See `docs/report-worker-isolation.md` in the source repository for the supported OS isolation baseline and resource budgets.
