using System.Security.Cryptography;
using System.Text;
using DatasetProcessingFunction.Domain.ValueObjects;
using FluentAssertions;

namespace DatasetProcessingFunction.UnitTests.Domain;

public sealed class SourceIdentityTests
{
    private const string Url =
        "https://oedi-data-lake.s3.amazonaws.com/pvdaq/2023-solar-data-prize/9068_OEDI/data/9068_ac_power_data.csv";

    [Fact]
    public void DatasetId_IsSiteIdUnderscoreCategory()
    {
        var id = new SourceIdentity(9068, "ac_power", Url, "PVDAQ");
        id.DatasetId.Should().Be("9068_ac_power");
    }

    [Fact]
    public void SourceObjectId_IsFirst16LowercaseHexOfSha256OverUtf8SourceUrl()
    {
        var expected = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Url)))
            .ToLowerInvariant()[..16];

        var id = new SourceIdentity(9068, "ac_power", Url, "PVDAQ");

        id.SourceObjectId.Should().Be(expected);
        id.SourceObjectId.Should().MatchRegex("^[0-9a-f]{16}$");
    }

    [Fact]
    public void SourceObjectId_IsIdenticalAcrossVersions_SinceVersionIsNotPartOfIdentity()
    {
        var v1 = new SourceIdentity(9068, "ac_power", Url, "PVDAQ");
        var v2 = new SourceIdentity(9068, "ac_power", Url, "PVDAQ");

        v2.SourceObjectId.Should().Be(v1.SourceObjectId);
        v2.Should().Be(v1);
    }

    [Fact]
    public void SourceObjectId_DiffersForADifferentFile()
    {
        var a = new SourceIdentity(9068, "ac_power", Url, "PVDAQ");
        var b = new SourceIdentity(9068, "ac_power", Url.Replace("ac_power_data", "ac_power_data_v1"), "PVDAQ");

        b.SourceObjectId.Should().NotBe(a.SourceObjectId);
    }

    [Fact]
    public void Constructor_RejectsMissingParts()
    {
        var blankCategory = () => new SourceIdentity(9068, " ", Url, "PVDAQ");
        var blankUrl = () => new SourceIdentity(9068, "ac_power", "", "PVDAQ");
        var badSite = () => new SourceIdentity(0, "ac_power", Url, "PVDAQ");

        blankCategory.Should().Throw<ArgumentException>();
        blankUrl.Should().Throw<ArgumentException>();
        badSite.Should().Throw<ArgumentOutOfRangeException>();
    }
}
