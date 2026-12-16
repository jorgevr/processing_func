using Azure;
using DatasetProcessingFunction.Infrastructure.Configuration;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Polly;
using Polly.Registry;

namespace DatasetProcessingFunction.UnitTests.Infrastructure.Configuration;

/// <summary>
/// T010: the <c>state-write</c> and <c>quarantine-write</c> Polly v8 pipelines have the same retry
/// shape as <c>adls-read</c> (2 retries, exponential, jitter, transient statuses only). 404 and 412
/// are never retried: 404 is not transient and 412 is a lost optimistic-concurrency race the caller
/// must re-read, not repeat (R3.2, R3.10).
/// </summary>
public sealed class WriteResilienceTests
{
    public static TheoryData<string> WritePipelines => new()
    {
        ServiceCollectionExtensions.StateWritePipeline,
        ServiceCollectionExtensions.QuarantineWritePipeline,
    };

    [Fact]
    public void PipelineNames_AreTheDocumentedOnes()
    {
        ServiceCollectionExtensions.StateWritePipeline.Should().Be("state-write");
        ServiceCollectionExtensions.QuarantineWritePipeline.Should().Be("quarantine-write");
    }

    [Theory]
    [MemberData(nameof(WritePipelines))]
    public void PipelineIsRegisteredInDi(string name)
    {
        var provider = BuildProvider();

        provider.GetPipeline(name).Should().NotBeNull();
    }

    [Theory]
    [MemberData(nameof(WritePipelines))]
    public async Task NotFound404_IsNotRetried(string name) => await AssertNotRetried(name, status: 404);

    [Theory]
    [MemberData(nameof(WritePipelines))]
    public async Task PreconditionFailed412_IsNotRetried(string name) => await AssertNotRetried(name, status: 412);

    [Theory]
    [InlineData(400)]
    [InlineData(403)]
    [InlineData(409)]
    public async Task OtherNonTransientStatuses_AreNotRetried(int status) =>
        await AssertNotRetried(ServiceCollectionExtensions.QuarantineWritePipeline, status);

    [Theory]
    [InlineData(408)]
    [InlineData(429)]
    [InlineData(500)]
    [InlineData(503)]
    public async Task TransientStatuses_AreRetriedTwice_ThenSurface(int status)
    {
        var pipeline = BuildFastPipeline();
        var attempts = 0;

        var act = async () => await pipeline.ExecuteAsync(_ =>
        {
            attempts++;
            throw new RequestFailedException(status, "transient");
        });

        await act.Should().ThrowAsync<RequestFailedException>();
        attempts.Should().Be(3, "1 initial attempt + 2 retries");
    }

    [Fact]
    public async Task TransientFailure_ThenSuccess_Completes()
    {
        var pipeline = BuildFastPipeline();
        var attempts = 0;

        var result = await pipeline.ExecuteAsync(_ =>
        {
            attempts++;
            if (attempts < 3) throw new RequestFailedException(503, "busy");
            return ValueTask.FromResult("ok");
        });

        result.Should().Be("ok");
        attempts.Should().Be(3);
    }

    [Fact]
    public async Task IOException_IsRetried()
    {
        var pipeline = BuildFastPipeline();
        var attempts = 0;

        var act = async () => await pipeline.ExecuteAsync(_ =>
        {
            attempts++;
            throw new IOException("reset");
        });

        await act.Should().ThrowAsync<IOException>();
        attempts.Should().Be(3);
    }

    private static async Task AssertNotRetried(string pipelineName, int status)
    {
        var pipeline = BuildProvider().GetPipeline(pipelineName);
        var attempts = 0;

        var act = async () => await pipeline.ExecuteAsync(_ =>
        {
            attempts++;
            throw new RequestFailedException(status, "not transient");
        });

        await act.Should().ThrowAsync<RequestFailedException>();
        attempts.Should().Be(1);
    }

    private static ResiliencePipelineProvider<string> BuildProvider()
    {
        var services = new ServiceCollection();
        services.AddDataStorage(new ConfigurationBuilder().Build());
        return services.BuildServiceProvider().GetRequiredService<ResiliencePipelineProvider<string>>();
    }

    private static ResiliencePipeline BuildFastPipeline() =>
        new ResiliencePipelineBuilder()
            .AddWriteRetry(delay: TimeSpan.Zero)
            .Build();
}
