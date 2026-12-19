using HardwareTest.Core.Credentials;
using HardwareTest.Core.Reporting;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.Core.Time;
using HardwareTest.Reporting.Pdf;
using HardwareTest.MachinePolicy;
using Microsoft.Extensions.DependencyInjection;

namespace HardwareTest.Reporting;

public static class ReportingServiceCollectionExtensions
{
    /// Adds the report services and the PDF certification adapter used by the existing credential providers.
    public static IServiceCollection AddHardwareTestReporting(this IServiceCollection services)
    {
        _ = services.AddSingleton<PdfCertificateSigner>(PadesSignature.TrySign);
        _ = services.AddSingleton<IReportService>(sp =>
            new TypstReportService(
                sp.GetRequiredService<IRunStore>(),
                sp.GetRequiredService<AppSettings>(),
                sp.GetRequiredService<ISuiteRunStore>()));
        _ = services.AddSingleton<IReportAttestationService>(sp =>
            new ReportAttestationService(
                sp.GetRequiredService<IOperatorCredentialBroker>(),
                sp.GetRequiredService<IRunStore>(),
                sp.GetRequiredService<AppSettings>(),
                sp.GetRequiredService<IMachinePolicyProvider>(),
                sp.GetRequiredService<IClock>(),
                new Lazy<IReportService>(sp.GetRequiredService<IReportService>)));
        return services;
    }
}
