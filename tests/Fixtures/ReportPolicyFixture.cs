using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using HardwareTest.Core.IO;
using HardwareTest.Core.Reporting;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Serialization;
using HardwareTest.Core.Settings;
using HardwareTest.Core.Time;
using HardwareTest.Reporting.Pdf;
using HardwareTest.MachinePolicy;

namespace HardwareTest.Core.Credentials;

internal sealed class FixtureReportAttestationService : ReportAttestationService
{
    internal FixtureReportAttestationService(
        IOperatorCredentialBroker broker,
        IRunStore runStore,
        AppSettings settings,
        IClock? clock = null,
        Lazy<IReportService>? reports = null,
        IReportRevisionStore? revisions = null)
        : base(broker, runStore, settings, new RepositoryTestMachinePolicyProvider(settings, broker),
            clock, reports, revisions)
    {
    }

    internal FixtureReportAttestationService(IOperatorCredentialBroker broker, IRunStore runStore,
        AppSettings settings, IMachinePolicyProvider machinePolicy, IClock? clock = null,
        Lazy<IReportService>? reports = null, IReportRevisionStore? revisions = null)
        : base(broker, runStore, settings, machinePolicy, clock, reports, revisions) { }
}

internal sealed class RepositoryTestMachinePolicyProvider(
    AppSettings settings,
    IOperatorCredentialBroker broker) : IMachinePolicyProvider
{
    public MachinePolicySnapshot Capture()
    {
        var active = broker is SettingsBackedCredentialBroker configured ? configured.Snapshot() : broker;
        var mock = active.IsMock;
        var version = mock
            ? $"repository-test-mock-{settings.UseMockOperatorCredential}-{settings.UseMockVisa}"
            : "repository-test-physical";
        return new MachinePolicySnapshot(
            version,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(version))),
            "repository-test-station",
            mock ? MachinePolicyModes.IsolatedNonProduction : MachinePolicyModes.Physical,
            MachinePolicyPurposes.Operator,
            AppContext.BaseDirectory,
            Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "HardwareTest"),
            Path.Combine(AppContext.BaseDirectory, "HardwareTest.OpenTap.Worker"),
            mock && settings.UseMockOperatorCredential,
            mock && settings.UseMockVisa,
            false,
            [],
            [],
            settings.RequireAttestationBeforeExport,
            settings.AllowPresenceInLieuOfSigning,
            settings.PhysicalSigningBackend,
            string.IsNullOrWhiteSpace(settings.Pkcs11LibraryPath) ? null : settings.Pkcs11LibraryPath,
            mock ? new HashSet<string>(StringComparer.Ordinal) : new HashSet<string>(settings.ReadSigningPolicy()?.ApprovedSignerThumbprints ?? [], StringComparer.Ordinal));
    }
}
