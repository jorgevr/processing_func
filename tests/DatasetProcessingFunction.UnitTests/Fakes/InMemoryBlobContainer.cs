using System.Collections.Concurrent;
using System.Globalization;

namespace DatasetProcessingFunction.UnitTests.Fakes;

/// <summary>
/// In-memory stand-in for one blob container, shared by writer and state-store tests (spec 003).
/// Supports put, get, delete, list by prefix, ETag-conditional writes and delete-by-prefix.
/// Thread-safe so concurrency tests can interleave callers.
/// </summary>
public sealed class InMemoryBlobContainer
{
    private readonly object _gate = new();
    private readonly SortedDictionary<string, Entry> _blobs = new(StringComparer.Ordinal);
    private long _etagCounter;

    public sealed record Entry(byte[] Content, string ETag);

    /// <summary>Raised when a conditional write or delete does not match the current ETag (HTTP 412).</summary>
    public sealed class PreconditionFailedException(string name)
        : Exception($"Precondition failed for blob '{name}'.")
    {
        public string BlobName { get; } = name;
    }

    public int Count
    {
        get { lock (_gate) return _blobs.Count; }
    }

    public bool IsEmpty => Count == 0;

    /// <summary>
    /// Creates or replaces a blob and returns its new ETag. <paramref name="ifMatch"/> requires the
    /// current ETag to equal it; <paramref name="ifNoneMatchAny"/> requires the blob not to exist.
    /// </summary>
    public string Put(string name, byte[] content, string? ifMatch = null, bool ifNoneMatchAny = false)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        lock (_gate)
        {
            var exists = _blobs.TryGetValue(name, out var current);
            if (ifNoneMatchAny && exists)
                throw new PreconditionFailedException(name);
            if (ifMatch is not null && (!exists || current!.ETag != ifMatch))
                throw new PreconditionFailedException(name);

            var etag = "\"" + (++_etagCounter).ToString(CultureInfo.InvariantCulture) + "\"";
            _blobs[name] = new Entry((byte[])content.Clone(), etag);
            return etag;
        }
    }

    public string Put(string name, string text, string? ifMatch = null, bool ifNoneMatchAny = false) =>
        Put(name, System.Text.Encoding.UTF8.GetBytes(text), ifMatch, ifNoneMatchAny);

    public bool Exists(string name)
    {
        lock (_gate) return _blobs.ContainsKey(name);
    }

    /// <summary>Returns the blob, or <c>null</c> when it does not exist. A read never writes.</summary>
    public Entry? Get(string name)
    {
        lock (_gate)
            return _blobs.TryGetValue(name, out var e) ? new Entry((byte[])e.Content.Clone(), e.ETag) : null;
    }

    public string? GetText(string name) =>
        Get(name) is { } e ? System.Text.Encoding.UTF8.GetString(e.Content) : null;

    /// <summary>Deletes one blob; returns whether it existed. Honours <paramref name="ifMatch"/>.</summary>
    public bool Delete(string name, string? ifMatch = null)
    {
        lock (_gate)
        {
            if (!_blobs.TryGetValue(name, out var current))
                return false;
            if (ifMatch is not null && current.ETag != ifMatch)
                throw new PreconditionFailedException(name);
            return _blobs.Remove(name);
        }
    }

    /// <summary>Names of every blob whose name starts with <paramref name="prefix"/>, ordinal order.</summary>
    public IReadOnlyList<string> List(string prefix = "")
    {
        lock (_gate)
            return _blobs.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList();
    }

    /// <summary>Deletes every blob under <paramref name="prefix"/>; returns how many were removed.</summary>
    public int DeleteByPrefix(string prefix)
    {
        lock (_gate)
        {
            var doomed = _blobs.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList();
            foreach (var k in doomed) _blobs.Remove(k);
            return doomed.Count;
        }
    }
}
