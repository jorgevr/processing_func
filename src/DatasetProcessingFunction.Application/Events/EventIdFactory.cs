using System.Security.Cryptography;
using System.Text;

namespace DatasetProcessingFunction.Application.Events;

/// <summary>
/// Derives the outbound event id from the inbound one (spec 003 R3.9, R3.10): a name-based (version 5) UUID over
/// a fixed purpose string and the inbound event id, so a redelivery of the same inbound event reuses the same
/// outbound id and a consumer can discard the duplicate.
/// </summary>
public static class EventIdFactory
{
    private const string DatasetValidatedPurpose = "solar.pvdaq.dataset.validated.v1";

    // Fixed namespace of this service's derived event ids. Never change it: it would change every derived id.
    private static readonly Guid Namespace = new("6f1b7a52-3c4e-5d90-8a17-c2e94b0d1f36");

    /// <summary>The <c>dataset-validated</c> event id for the inbound event <paramref name="inboundEventId"/>.</summary>
    public static string ForDatasetValidated(string inboundEventId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inboundEventId);

        var name = Encoding.UTF8.GetBytes($"{DatasetValidatedPurpose}:{inboundEventId.Trim().ToLowerInvariant()}");
        var input = Namespace.ToByteArray(bigEndian: true).Concat(name).ToArray();
        var hash = SHA1.HashData(input);

        var bytes = hash[..16];
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x50); // version 5
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80); // RFC 4122 variant
        return new Guid(bytes, bigEndian: true).ToString("D");
    }
}
