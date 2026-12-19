using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Buffers.Binary;
using HardwareTest.Core.Settings;
using HardwareTest.MachinePolicy;

namespace HardwareTest.Core.Credentials;

internal sealed record ApprovedPkcs11Module(string Path, string LoadPath, string Sha256, string PolicyIdentity);

internal sealed class Pkcs11ModuleApprovalException(string message, Exception? inner = null) : Exception(message, inner)
{
}

/// Opens only the PKCS#11 module named by a freshly authenticated machine-policy snapshot.
internal static class Pkcs11ModuleResolver
{
    internal static EffectiveMachinePolicy ReadCurrentPolicy()
        => MachineSigningPolicyProjection.LoadCurrent();

    public static ApprovedPkcs11Module ResolveApproved(EffectiveMachinePolicy policy)
        => ResolveApproved(policy, PlatformMachineTrustProvider.Instance);

    internal static ApprovedPkcs11Module ResolveApproved(
        EffectiveMachinePolicy policy,
        IMachineTrustProvider trust)
    {
        using var lease = OpenValidated(policy, trust);
        return new(lease.CanonicalPath, lease.LoadPath, lease.Sha256, policy.Identity);
    }

    public static T OpenApproved<T>(EffectiveMachinePolicy policy, Func<string, T> open)
        => OpenApproved(policy, PlatformMachineTrustProvider.Instance, open);

    internal static T OpenApproved<T>(
        EffectiveMachinePolicy policy,
        IMachineTrustProvider trust,
        Func<string, T> open)
    {
        ArgumentNullException.ThrowIfNull(open);
        using var lease = OpenValidated(policy, trust);
        lease.Revalidate();
        return open(lease.LoadPath);
    }

    internal static bool IsCompatibleArchitecture(string path, Architecture? architecture = null)
    {
        if (!File.Exists(path)) return false;
        try
        {
            using var input = File.OpenRead(path);
            return IsCompatibleArchitecture(input, architecture);
        }
        catch (Exception error) when (error is IOException or BadImageFormatException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static bool IsCompatibleArchitecture(Stream input, Architecture? architecture = null)
    {
        input.Position = 0;
        Span<byte> magic = stackalloc byte[4];
        if (input.Read(magic) != magic.Length)
        {
            input.Position = 0;
            return false;
        }
        if (magic.SequenceEqual("\u007fELF"u8))
        {
            input.Position = 0;
            Span<byte> header = stackalloc byte[20];
            if (input.Read(header) != header.Length
                || header[5] != 1)
            {
                input.Position = 0;
                return false;
            }
            var expectedMachine = (architecture ?? RuntimeInformation.ProcessArchitecture) switch
            {
                Architecture.X86 => (ushort)3,
                Architecture.X64 => (ushort)62,
                Architecture.Arm64 => (ushort)183,
                _ => (ushort)0,
            };
            var expectedClass = (architecture ?? RuntimeInformation.ProcessArchitecture) == Architecture.X86 ? (byte)1 : (byte)2;
            var compatible = expectedMachine != 0 && header[4] == expectedClass
                && BinaryPrimitives.ReadUInt16LittleEndian(header[18..20]) == expectedMachine;
            input.Position = 0;
            return compatible;
        }
        input.Position = 0;
        using var pe = new PEReader(input, PEStreamOptions.LeaveOpen);
        var expected = (architecture ?? RuntimeInformation.ProcessArchitecture) switch
        {
            Architecture.X86 => Machine.I386,
            Architecture.X64 => Machine.Amd64,
            Architecture.Arm64 => Machine.Arm64,
            _ => (Machine)0,
        };
        input.Position = 0;
        return expected != (Machine)0 && pe.PEHeaders.CoffHeader.Machine == expected;
    }

    private static ITrustedNativeModuleLease OpenValidated(
        EffectiveMachinePolicy policy,
        IMachineTrustProvider trust)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(trust);
        if (policy.SigningBackend != MachineSigningBackend.Pkcs11)
            throw new Pkcs11ModuleApprovalException("Machine policy does not approve PKCS#11 signing.");
        try
        {
            var lease = trust.OpenNativeModule(policy.ModuleRoot, policy.ModulePath, policy.ModuleSha256);
            try
            {
                if (!IsCompatibleArchitecture(lease.Content))
                    throw new Pkcs11ModuleApprovalException("Approved PKCS#11 middleware architecture does not match this process.");
                return lease;
            }
            catch
            {
                lease.Dispose();
                throw;
            }
        }
        catch (Pkcs11ModuleApprovalException) { throw; }
        catch (Exception error) when (error is MachinePolicyException or IOException or UnauthorizedAccessException
                                      or ArgumentException or NotSupportedException
                                      or BadImageFormatException)
        {
            throw new Pkcs11ModuleApprovalException("Machine-approved PKCS#11 middleware could not be validated.", error);
        }
    }
}
