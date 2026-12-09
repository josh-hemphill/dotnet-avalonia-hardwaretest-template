using HardwareTest.Core.Hardware;
using Microsoft.Win32;

namespace HardwareTest.Features.Settings;

internal static class StationSerialDiscovery
{
    internal static string[] Enumerate()
    {
        IEnumerable<string> ports = [];
        if (OperatingSystem.IsWindows())
        {
            using var serial = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DEVICEMAP\SERIALCOMM");
            if (serial is not null)
            {
                var found = new List<string>();
                foreach (var name in serial.GetValueNames().Take(1024))
                    if (serial.GetValue(name) is string address) found.Add(address);
                ports = found;
            }
        }
        else if (OperatingSystem.IsLinux() && Directory.Exists("/sys/class/tty"))
        {
            ports = Directory.EnumerateDirectories("/sys/class/tty")
                .Where(tty => Directory.Exists(Path.Combine(tty, "device")))
                .Select(tty => "/dev/" + Path.GetFileName(tty))
                .Where(File.Exists);
        }

        var canonical = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var port in ports.Take(1024))
        {
            try { _ = canonical.Add(SerialEndpointOwnership.CanonicalEndpoint(port)); }
            catch (ArgumentException) { }
        }
        return [.. canonical];
    }
}
