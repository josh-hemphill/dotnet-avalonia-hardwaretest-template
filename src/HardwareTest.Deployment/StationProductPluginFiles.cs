using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace HardwareTest.Deployment;

public static class StationProductPluginFiles
{
    public sealed record Payload(string Destination, byte[] Bytes, UnixFileMode? Mode);

    public static Payload[] Capture(string root, StationRecipe recipe, StationProductPlugin plugin, string rid)
    {
        if (!PortableSegment(plugin.Directory) || !PortableSegment(plugin.Assembly))
            throw new InvalidDataException("The product plugin directory and assembly must be portable names.");
        if (ReservedProductAssembly(plugin.Assembly))
            throw new InvalidDataException($"'{plugin.Assembly}' is owned by the application and cannot be a product plugin.");

        var prefix = plugin.Directory + "/";
        var entryPoint = prefix + plugin.Assembly + ".dll";
        var seenEntryPoint = false;
        var destinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var identities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var payload = new List<Payload>();
        long bytes = 0;
        foreach (var file in recipe.PluginFiles.Where(file => file.Rid is null || file.Rid == rid))
        {
            if (!file.Destination.StartsWith(prefix, StringComparison.Ordinal)
                || !file.Destination.Split('/').All(PortableSegment)
                || string.Equals(file.Destination, prefix + "package.xml", StringComparison.OrdinalIgnoreCase)
                || !destinations.Add(file.Destination))
            {
                throw new InvalidDataException($"Expected a unique portable product plugin destination: {file.Destination}.");
            }
            var path = DeploymentFiles.Under(root, file.Source);
            DeploymentFiles.RequireRegular(path);
            using var input = File.OpenRead(path);
            if (input.Length > 16_000_000 || input.Length > 32_000_000 - bytes)
                throw new InvalidDataException("The product plugin payload exceeds the supported bound.");
            var content = new byte[checked((int)input.Length)];
            input.ReadExactly(content);
            if (input.ReadByte() != -1) throw new IOException("A product plugin file grew during capture.");

            if (file.Destination.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            {
                var basename = Path.GetFileNameWithoutExtension(file.Destination);
                using var pe = new PEReader(new MemoryStream(content, writable: false));
                var metadata = pe.HasMetadata ? pe.GetMetadataReader() : null;
                var identity = metadata is { IsAssembly: true } ? metadata.GetString(metadata.GetAssemblyDefinition().Name) : null;
                var isEntryPoint = string.Equals(file.Destination, entryPoint, StringComparison.OrdinalIgnoreCase);
                if (IsHostAssembly(basename, plugin.Assembly)
                    || (identity is not null && (!identity.Equals(basename, StringComparison.OrdinalIgnoreCase) || !identities.Add(identity)))
                    || isEntryPoint != string.Equals(identity, plugin.Assembly, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"Product plugin file '{file.Destination}' conflicts with its assembly identity.");
                }
                seenEntryPoint |= isEntryPoint;
            }
            bytes += content.LongLength;
            payload.Add(new(file.Destination, content, OperatingSystem.IsWindows() ? null : File.GetUnixFileMode(path) & (UnixFileMode)0x1FF));
        }
        if (!seenEntryPoint) throw new InvalidDataException($"The station recipe does not include the product plugin for {rid}.");
        return [.. payload];
    }

    internal static bool PortableSegment(string name)
        => name.Length > 0 && name == name.Trim() && !name.EndsWith('.')
            && name.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_' or ' ')
            && name.Split('.')[0].ToUpperInvariant() is not ("CON" or "PRN" or "AUX" or "NUL" or
                "COM1" or "COM2" or "COM3" or "COM4" or "COM5" or "COM6" or "COM7" or "COM8" or "COM9" or
                "LPT1" or "LPT2" or "LPT3" or "LPT4" or "LPT5" or "LPT6" or "LPT7" or "LPT8" or "LPT9");

    private static bool IsHostAssembly(string name, string productAssembly)
        => !name.Equals(productAssembly, StringComparison.OrdinalIgnoreCase)
            && !name.Equals("InstrumentComponents.IO", StringComparison.OrdinalIgnoreCase)
            && !name.Equals("InstrumentComponents.Analysis", StringComparison.OrdinalIgnoreCase)
            && (name.StartsWith("OpenTap", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("HardwareTest", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("InstrumentComponents", StringComparison.OrdinalIgnoreCase));

    private static bool ReservedProductAssembly(string name)
        => name.Equals("OpenTap", StringComparison.OrdinalIgnoreCase) || name.StartsWith("OpenTap.", StringComparison.OrdinalIgnoreCase)
            || name.Equals("InstrumentComponents", StringComparison.OrdinalIgnoreCase) || name.StartsWith("InstrumentComponents.", StringComparison.OrdinalIgnoreCase)
            || name.Equals("HardwareTest", StringComparison.OrdinalIgnoreCase)
            || (name.StartsWith("HardwareTest.", StringComparison.OrdinalIgnoreCase) && !name.StartsWith("HardwareTest.Examples.", StringComparison.OrdinalIgnoreCase));
}
