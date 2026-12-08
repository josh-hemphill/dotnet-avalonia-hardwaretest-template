# HardwareTest Releases

Download the platform archive and test-set starter from [GitHub Releases](https://github.com/josh-hemphill/dotnet-avalonia-hardwaretest-template/releases). The Windows x64 ZIP and Linux x64 tarball each contain Operator at the root, Authoring in `authoring/`, the matching Worker and OpenTAP assets, and auxiliary CLI tooling in `tooling/`. Review and agree to the [IVI Foundation VISA terms](https://www.nuget.org/packages/IviFoundation.Visa/8.0.2/License) before downloading an application archive. Verify the archive against `SHA256SUMS.txt`. Use Windows ZIP extraction or `tar -xf <archive>` on Linux, and keep the extracted app tree together. The auxiliary CLI publishes are framework-dependent. The self-contained desktop app builds still require their OS and instrument middleware prerequisites.

The starter ZIP contains a sample Authoring workspace, the exact release and archive hashes, and a GitHub Actions job that validates and packs the workspace against that release. Extract the starter into a new test-set repository. Follow its README for the mock run and production handoff. Packaging uses the .NET SDK pinned in the starter. For table-backed procedures, use the full program TapPackage or qualified staging that preserves the assets relative to their plan.

Platform archives also include the self-contained `HardwareTest.Deploy` CLI in `tooling/deploy/`. Use the starter's station recipe to assemble an installed test set from the pinned release, run a simulated acceptance check, and pass the same payload to installer or image builders. C# runners can use the `HardwareTest.Deployment` NuGet package from the same release. [SDK and recipe](../src/HardwareTest.Deployment/README.md) · [Starter workflow](../starters/test-set/README.md)

The same release includes the `HardwareTest.Reporting.Pdf` NuGet package for .NET tools that render Typst or waveform PDFs or verify embedded certification. Add the downloaded package to your NuGet feed and restore its dependencies from an approved source. The standard Operator archive already includes PDF support. [PDF package](../src/HardwareTest.Reporting.Pdf/README.md)

## Build your own platform archive

For builders who need to review source and control dependency retrieval, build a compatible native kit from a pinned local checkout and use the same deployment recipe. The build accepts only the supplied NuGet configuration and a local instrument package. [Source build and station deployment](source-deployment.md)

## Maintainer release workflow

1. Run **HardwareTest release** on the default branch with a new tag that matches the binary version prefix. For example, use `v0.1.0-preview.2`, or use the matching stable version without a suffix. Supported preview suffixes are `-alpha.N`, `-beta.N`, `-rc.N`, and `-preview.N`.
2. The native jobs publish, extract and verify both archives. The checks cover executable presence and Linux permissions, the matching build identity, shipped OpenTAP assets, starter bootstrap and strict validation, program packing, and a table-backed mock run using the extracted Worker. The workflow assembles both platforms only after the checks pass and adds the starter and SHA-256 manifest.
3. Review the draft and its exact source commit, asset names, digests, and source and license notices. Publish the draft from GitHub Releases after confirming redistribution requirements. Each archive includes the miPDFlib Apache-2.0 license and notice, the IVI Foundation VISA agreement, and a versioned notice and source index in `licenses/DEPENDENCIES.md`. See [third-party notices](../THIRD-PARTY-NOTICES.md).

The release workflow also verifies packaging on relevant pull requests. Only a manual run on the default branch can create a release draft. Existing release tags are preserved. Retain approved app and test-set releases together for upgrades and rollback.
