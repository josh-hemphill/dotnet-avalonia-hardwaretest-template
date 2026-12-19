namespace HardwareTest.MachinePolicy;

// Only direct, identifiable local media can back Linux PKCS#11 authority or modules.
// sysRoot is a deterministic fixture seam. Production always supplies the kernel's /sys.
internal static class LinuxBlockMedia
{
    internal static string DeviceKey(ulong device)
    {
        // Linux dev_t layout, equivalent to major(3) and minor(3).
        var major = ((device >> 8) & 0xfff) | ((device >> 32) & 0xfffff000);
        var minor = (device & 0xff) | ((device >> 12) & 0xffffff00);
        return FormattableString.Invariant($"{major}:{minor}");
    }

    internal static void RequireFixed(ulong device, long filesystem, string sysRoot)
    {
        const string refusal = "PKCS#11 requires a verified fixed local disk for every trusted path component.";
        if (filesystem is not (0xEF53 or 0x58465342)) // ext family or XFS
            throw new MachinePolicyException(refusal);
        try
        {
            var key = DeviceKey(device);
            var target = Directory.ResolveLinkTarget(Path.Combine(sysRoot, "dev", "block", key), true);
            if (target is not DirectoryInfo node || !node.Exists ||
                File.ReadAllText(Path.Combine(node.FullName, "dev")).Trim() != key)
                throw new MachinePolicyException(refusal);

            var relative = Path.GetRelativePath(Path.Combine(sysRoot, "devices"), node.FullName);
            var parts = relative.Split('/');
            if (!parts[0].StartsWith("pci", StringComparison.Ordinal)
                || !parts.Any(part => part == "nvme" || Numbered(part, "ata"))
                || parts.Any(part => Numbered(part, "usb") || part == "virtual" || part == "nvme-fabrics"))
                throw new MachinePolicyException(refusal);

            var disk = node;
            var partition = Path.Combine(node.FullName, "partition");
            if (File.Exists(partition))
            {
                if (!uint.TryParse(File.ReadAllText(partition).Trim(), out var number) || number == 0)
                    throw new MachinePolicyException(refusal);
                disk = node.Parent ?? throw new MachinePolicyException(refusal);
            }
            if (File.ReadAllText(Path.Combine(disk.FullName, "removable")).Trim() != "0")
                throw new MachinePolicyException(refusal);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            throw new MachinePolicyException(refusal, error);
        }
    }

    private static bool Numbered(string value, string prefix)
        => value.StartsWith(prefix, StringComparison.Ordinal) && uint.TryParse(value.AsSpan(prefix.Length), out _);
}
