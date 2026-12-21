using System.Reflection;
using DatasetProcessingFunction.Infrastructure.Storage;
using FluentAssertions;

namespace DatasetProcessingFunction.UnitTests.Infrastructure;

/// <summary>T057: the schema embedded in Infrastructure is the spec's proposed contract, byte for byte (brief FR-13).</summary>
public sealed class QualityRecordSchemaParityTests
{
    private const string SpecSchemaRelativePath =
        "specs/003-silver-quarantine-quality/contracts/quality-record.v1.schema.json";

    [Fact]
    public void EmbeddedSchema_IsByteIdenticalToTheSpecContract()
    {
        var specPath = Path.Combine(FindRepoRoot(), SpecSchemaRelativePath);
        var expected = File.ReadAllBytes(specPath);

        using var stream = typeof(QualityRecordWriter).Assembly
            .GetManifestResourceStream(QualityRecordWriter.EmbeddedResourceName);
        stream.Should().NotBeNull("the quality record schema must be embedded in the Infrastructure assembly");
        using var buffer = new MemoryStream();
        stream!.CopyTo(buffer);

        buffer.ToArray().Should().Equal(expected);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, SpecSchemaRelativePath)))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException(
            $"Could not find '{SpecSchemaRelativePath}' above '{AppContext.BaseDirectory}'.");
    }
}
