using System.Globalization;
using Avalonia.Data.Converters;
using HardwareTest.OpenTap.Plugins.Instruments;

namespace HardwareTest.Authoring;

public sealed class InstrumentTimeoutLabelConverter : IValueConverter
{
    public static InstrumentTimeoutLabelConverter Instance { get; } = new();
    public static IValueConverter Placeholder { get; } = new FuncValueConverter<AuthoringInstrumentAdapter, string>(PlaceholderText);

    internal static string PlaceholderText(AuthoringInstrumentAdapter? adapter)
        => adapter?.ConfigurationFields.Contains("IoTimeoutMilliseconds") != true ? string.Empty
            : adapter.TypeId == DeviceDriverCatalog.RegisteredTypeId
                ? "Inherit station or use 5000 ms (100–120000)" : "Adapter default (5000 ms)";

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is AuthoringInstrumentAdapter adapter
            ? adapter.ConfigurationFields.Contains("IoTimeoutMilliseconds")
                ? $"I/O timeout — {adapter.DisplayName} (ms)"
                : $"I/O timeout — unsupported by {adapter.DisplayName}"
            : "I/O timeout — select an instrument type";
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
