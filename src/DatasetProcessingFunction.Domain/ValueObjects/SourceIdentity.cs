using System.Security.Cryptography;
using System.Text;

namespace DatasetProcessingFunction.Domain.ValueObjects;

/// <summary>
/// Identity of one source file: the dataset it belongs to and a stable key derived from its origin
/// URL (spec 003 data-model, R3.5). The key does not depend on the ingestion version, so every
/// version of the same file maps to the same <see cref="SourceObjectId"/>, while two different files
/// of the same dataset never share one.
/// </summary>
public sealed record SourceIdentity
{
    private const int SourceObjectIdLength = 16;

    public long SiteId { get; }
    public string Category { get; }
    public string SourceUrl { get; }
    public string SourceVendor { get; }

    /// <summary><c>{site_id}_{category}</c>.</summary>
    public string DatasetId { get; }

    /// <summary>First 16 lowercase hex characters of SHA-256 over the UTF-8 <see cref="SourceUrl"/>.</summary>
    public string SourceObjectId { get; }

    public SourceIdentity(long siteId, string category, string sourceUrl, string sourceVendor)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(siteId, 1);
        ArgumentException.ThrowIfNullOrWhiteSpace(category);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceUrl);

        SiteId = siteId;
        Category = category;
        SourceUrl = sourceUrl;
        SourceVendor = sourceVendor ?? string.Empty;
        DatasetId = $"{siteId}_{category}";
        SourceObjectId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sourceUrl)))
            .ToLowerInvariant()[..SourceObjectIdLength];
    }
}
