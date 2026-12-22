using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Moq;
using Polly;
using Polly.Registry;

namespace DatasetProcessingFunction.UnitTests.Fakes;

/// <summary>
/// A <see cref="BlobServiceClient"/> over <see cref="InMemoryBlobContainer"/> that honours the ETag
/// conditions the processing state store sends (<c>If-Match</c>, <c>If-None-Match: *</c>), the way blob
/// storage does: 412 for a stale <c>If-Match</c>, 409 for create-if-absent on an existing blob, 404 on a
/// missing download. Counts writes so tests can assert a read never writes.
/// </summary>
internal sealed class StateBlobFake
{
    public const string ContainerName = "silver";

    private int _writes;

    public const string QuarantineContainerName = "quarantine";

    private const string AccountUri = "http://127.0.0.1:10000/devstoreaccount1";

    public StateBlobFake()
    {
        var service = new Mock<BlobServiceClient>();
        service.Setup(s => s.GetBlobContainerClient(ContainerName)).Returns(ContainerFor(ContainerName, Store));
        service.Setup(s => s.GetBlobContainerClient(QuarantineContainerName))
            .Returns(ContainerFor(QuarantineContainerName, Quarantine));
        Service = service.Object;
    }

    /// <summary>The <c>silver</c> container: state, quality records and Parquet partitions.</summary>
    public InMemoryBlobContainer Store { get; } = new();

    public InMemoryBlobContainer Quarantine { get; } = new();

    public BlobServiceClient Service { get; }

    public int Writes => Volatile.Read(ref _writes);

    /// <summary>Optional hook run just before each upload, so a test can interleave another writer.</summary>
    public Action<string>? BeforeUpload { get; set; }

    public static ResiliencePipelineProvider<string> Pipelines()
    {
        var provider = new Mock<ResiliencePipelineProvider<string>>();
        foreach (var name in new[] { "state-write", "quality-write", "quarantine-write" })
            provider.Setup(p => p.GetPipeline(name)).Returns(ResiliencePipeline.Empty);
        return provider.Object;
    }

    private BlobContainerClient ContainerFor(string containerName, InMemoryBlobContainer store)
    {
        var container = new Mock<BlobContainerClient>();
        container.SetupGet(c => c.Uri).Returns(new Uri($"{AccountUri}/{containerName}"));
        container.Setup(c => c.GetBlobClient(It.IsAny<string>()))
            .Returns((string name) => BlobFor(containerName, store, name));
        return container.Object;
    }

    private BlobClient BlobFor(string containerName, InMemoryBlobContainer store, string name)
    {
        var blob = new Mock<BlobClient>();
        // Mirrors the real SDK, whose BlobUriBuilder drops a trailing slash from the blob name.
        blob.SetupGet(b => b.Uri).Returns(new Uri($"{AccountUri}/{containerName}/{name.TrimEnd('/')}"));
        blob.Setup(b => b.UploadAsync(It.IsAny<Stream>(), true, It.IsAny<CancellationToken>()))
            .Returns((Stream content, bool _, CancellationToken _) =>
            {
                BeforeUpload?.Invoke(name);
                using var ms = new MemoryStream();
                content.CopyTo(ms);
                store.Put(name, ms.ToArray());
                Interlocked.Increment(ref _writes);
                return Task.FromResult(Response.FromValue(
                    BlobsModelFactory.BlobContentInfo(new ETag("e"), DateTimeOffset.UtcNow, [], "v1", 0L),
                    Mock.Of<Response>()));
            });
        blob.Setup(b => b.DeleteIfExistsAsync(
                It.IsAny<DeleteSnapshotsOption>(), It.IsAny<BlobRequestConditions>(), It.IsAny<CancellationToken>()))
            .Returns(() => Task.FromResult(Response.FromValue(store.Delete(name), Mock.Of<Response>())));
        blob.Setup(b => b.ExistsAsync(It.IsAny<CancellationToken>()))
            .Returns(() => Task.FromResult(Response.FromValue(store.Exists(name), Mock.Of<Response>())));
        blob.Setup(b => b.DownloadContentAsync(It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                var entry = store.Get(name)
                    ?? throw new RequestFailedException(404, "not found", "BlobNotFound", null);
                var details = BlobsModelFactory.BlobDownloadDetails(eTag: new ETag(entry.ETag));
                var result = BlobsModelFactory.BlobDownloadResult(new BinaryData(entry.Content), details);
                return Task.FromResult(Response.FromValue(result, Mock.Of<Response>()));
            });
        blob.Setup(b => b.UploadAsync(It.IsAny<Stream>(), It.IsAny<BlobUploadOptions>(), It.IsAny<CancellationToken>()))
            .Returns((Stream content, BlobUploadOptions options, CancellationToken _) =>
            {
                BeforeUpload?.Invoke(name);
                using var ms = new MemoryStream();
                content.CopyTo(ms);
                var ifMatch = options.Conditions?.IfMatch;
                var createOnly = options.Conditions?.IfNoneMatch == ETag.All;
                try
                {
                    var etag = store.Put(
                        name, ms.ToArray(),
                        ifMatch: ifMatch is { } m ? m.ToString() : null,
                        ifNoneMatchAny: createOnly);
                    Interlocked.Increment(ref _writes);
                    return Task.FromResult(Response.FromValue(
                        BlobsModelFactory.BlobContentInfo(new ETag(etag), DateTimeOffset.UtcNow, [], "v1", 0L),
                        Mock.Of<Response>()));
                }
                catch (InMemoryBlobContainer.PreconditionFailedException) when (createOnly)
                {
                    throw new RequestFailedException(409, "exists", "BlobAlreadyExists", null);
                }
                catch (InMemoryBlobContainer.PreconditionFailedException)
                {
                    throw new RequestFailedException(412, "condition not met", "ConditionNotMet", null);
                }
            });
        return blob.Object;
    }
}
