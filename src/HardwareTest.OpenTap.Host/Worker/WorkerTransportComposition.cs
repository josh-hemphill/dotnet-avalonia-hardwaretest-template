using HardwareTest.Core.Hardware;
using Ivi.Visa;
namespace HardwareTest.OpenTap.Host.Worker;

// Internal test composition: the public Worker never accepts an injection hook.
internal sealed record WorkerTransportComposition(VisaModeInnerBuilder Managed,
    Func<string, AccessModes, int, Ivi.Visa.IVisaSession> OpenNative, Action<global::OpenTap.TestPlan>? BindFixtureDevices = null,
    IReadOnlyList<string>? SimulatedDcOutputs = null);
