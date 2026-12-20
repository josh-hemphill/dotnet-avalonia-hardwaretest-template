using HardwareTest.ViewModels.Tests;
using OpenTap;
using Xunit;

[assembly: AssemblyFixture(typeof(OpenTapSettingsFixture))]

namespace HardwareTest.ViewModels.Tests;

public sealed class OpenTapSettingsFixture
{
    public OpenTapSettingsFixture()
    {
        // OpenTAP 9.35 exposes its settings type cache before it finishes populating it.
        // Complete the first lookup before parallel test collections construct TestSteps.
        PluginManager.Search();
        _ = ComponentSettingsList.GetContainer(typeof(Instrument));
    }
}
