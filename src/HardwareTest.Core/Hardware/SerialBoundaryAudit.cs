using System.Globalization;
using System.Text;

namespace HardwareTest.Core.Hardware;

/// <summary>Host audit boundary. Return only after the host accepts the immutable supervisor assertion.
/// Failure retains the unresolved endpoint. Implementations must not recursively confirm the same generation.</summary>
public interface ISerialBoundaryAudit
{
    void Record(SerialPeerBoundaryConfirmation confirmation);
}

/// <summary>Optional durable local audit adapter; no hardware access or peer-boundary inference.</summary>
public sealed class SerialBoundaryFileAudit
    : ISerialBoundaryAudit
{
    private readonly string _path;
    public SerialBoundaryFileAudit(string path)
    {
        if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("Use an absolute station audit path.", nameof(path));
        _path = path;
    }
    public void Record(SerialPeerBoundaryConfirmation confirmation)
    {
        ArgumentNullException.ThrowIfNull(confirmation);
        if (confirmation.ConfirmationId == Guid.Empty || confirmation.FailedGeneration == Guid.Empty
            || confirmation.HostConfirmedAtUtc.Offset != TimeSpan.Zero
            || SerialEndpointOwnership.CanonicalEndpoint(confirmation.Endpoint) != confirmation.Endpoint)
        {
            throw new ArgumentException("Use a complete canonical supervisor assertion.", nameof(confirmation));
        }
        // Endpoint is the registry's bounded canonical COM/tty spelling; IDs and
        // timestamps are invariant. Append and flush must succeed before owner admission.
        var line = string.Join('\t', "SerialPeerBoundaryHostAssertion", confirmation.ConfirmationId.ToString("D"),
            confirmation.Endpoint, confirmation.FailedGeneration.ToString("D"), confirmation.HostConfirmedAtUtc.ToString("O", CultureInfo.InvariantCulture)) + "\n";
        using var stream = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.Read);
        stream.Write(Encoding.UTF8.GetBytes(line)); stream.Flush(flushToDisk: true);
    }
}
