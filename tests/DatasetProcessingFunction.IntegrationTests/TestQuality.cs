using DatasetProcessingFunction.Application.Interfaces;
using DatasetProcessingFunction.Domain.ValueObjects;
using Moq;

namespace DatasetProcessingFunction.IntegrationTests;

/// <summary>A quality record writer that accepts every assessment, for suites that test something else.</summary>
internal static class TestQuality
{
    public static readonly Uri RecordUri =
        new("http://127.0.0.1:10000/devstoreaccount1/silver/_quality/9068_ac_power/abc/v1.json");

    public static IQualityRecordWriter Writer()
    {
        var mock = new Mock<IQualityRecordWriter>();
        mock.Setup(q => q.Prepare(It.IsAny<QualityAssessment>()))
            .Returns((QualityAssessment a) => new PreparedQualityRecord(a.Source, a.Version, "{}", RecordUri));
        mock.Setup(q => q.WriteAsync(It.IsAny<PreparedQualityRecord>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(RecordUri);
        return mock.Object;
    }
}
