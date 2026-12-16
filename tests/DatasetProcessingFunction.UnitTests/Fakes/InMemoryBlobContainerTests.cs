using FluentAssertions;

namespace DatasetProcessingFunction.UnitTests.Fakes;

public sealed class InMemoryBlobContainerTests
{
    [Fact]
    public void Put_ThenGet_RoundTripsContentAndCopiesBytes()
    {
        var c = new InMemoryBlobContainer();
        var bytes = new byte[] { 1, 2, 3 };
        c.Put("a/b.bin", bytes);
        bytes[0] = 9;

        c.Get("a/b.bin")!.Content.Should().Equal(1, 2, 3);
        c.Get("missing").Should().BeNull();
    }

    [Fact]
    public void Put_ChangesETagOnEveryWrite()
    {
        var c = new InMemoryBlobContainer();
        var e1 = c.Put("x", "1");
        var e2 = c.Put("x", "2");
        e2.Should().NotBe(e1);
        c.Get("x")!.ETag.Should().Be(e2);
    }

    [Fact]
    public void Put_IfMatch_WithStaleETag_Throws_AndKeepsContent()
    {
        var c = new InMemoryBlobContainer();
        var e1 = c.Put("x", "1");
        c.Put("x", "2");

        var act = () => c.Put("x", "3", ifMatch: e1);

        act.Should().Throw<InMemoryBlobContainer.PreconditionFailedException>();
        c.GetText("x").Should().Be("2");
    }

    [Fact]
    public void Put_IfMatch_OnMissingBlob_Throws()
    {
        var c = new InMemoryBlobContainer();
        var act = () => c.Put("x", "1", ifMatch: "\"1\"");
        act.Should().Throw<InMemoryBlobContainer.PreconditionFailedException>();
    }

    [Fact]
    public void Put_IfNoneMatchAny_OnlyCreates()
    {
        var c = new InMemoryBlobContainer();
        c.Put("x", "1", ifNoneMatchAny: true);
        var act = () => c.Put("x", "2", ifNoneMatchAny: true);
        act.Should().Throw<InMemoryBlobContainer.PreconditionFailedException>();
        c.GetText("x").Should().Be("1");
    }

    [Fact]
    public void List_FiltersByPrefix_InOrdinalOrder()
    {
        var c = new InMemoryBlobContainer();
        c.Put("d1/2026-01-01/a.parquet", "x");
        c.Put("d1/2026-01-02/a.parquet", "x");
        c.Put("d10/2026-01-01/a.parquet", "x");

        c.List("d1/").Should().Equal("d1/2026-01-01/a.parquet", "d1/2026-01-02/a.parquet");
    }

    [Fact]
    public void Delete_ReportsExistence_AndHonoursIfMatch()
    {
        var c = new InMemoryBlobContainer();
        var etag = c.Put("x", "1");

        c.Delete("nope").Should().BeFalse();
        var act = () => c.Delete("x", ifMatch: "\"stale\"");
        act.Should().Throw<InMemoryBlobContainer.PreconditionFailedException>();
        c.Delete("x", ifMatch: etag).Should().BeTrue();
        c.IsEmpty.Should().BeTrue();
    }

    [Fact]
    public void DeleteByPrefix_RemovesOnlyThatPrefix()
    {
        var c = new InMemoryBlobContainer();
        c.Put("q/a/v1/reason.json", "x");
        c.Put("q/a/v1/source.csv", "x");
        c.Put("q/a/v10/reason.json", "x");

        c.DeleteByPrefix("q/a/v1/").Should().Be(2);
        c.List().Should().Equal("q/a/v10/reason.json");
    }

    [Fact]
    public void Get_DoesNotWrite()
    {
        var c = new InMemoryBlobContainer();
        c.Get("x");
        c.Exists("x").Should().BeFalse();
        c.Count.Should().Be(0);
    }
}
