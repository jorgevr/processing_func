using Azure;
using Azure.Identity;
using Azure.Storage.Blobs;
using DatasetProcessingFunction.Application.Interfaces;
using DatasetProcessingFunction.Domain.Services;
using DatasetProcessingFunction.Infrastructure.Contracts;
using DatasetProcessingFunction.Infrastructure.SchemaRegistry;
using DatasetProcessingFunction.Infrastructure.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Polly;
using Polly.Registry;
using Polly.Retry;

namespace DatasetProcessingFunction.Infrastructure.Configuration;

/// <summary>
/// DI registration for the data-storage and schema-registry storage stacks — the only place
/// either is wired up; <c>Program.cs</c> just calls <see cref="AddDataStorage"/> and
/// <see cref="AddSchemaRegistry"/>.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>Polly pipeline guarding writes under <c>silver/_state/</c> (R3.10).</summary>
    public const string StateWritePipeline = "state-write";

    /// <summary>Polly pipeline guarding writes to the <c>quarantine</c> container (R3.2).</summary>
    public const string QuarantineWritePipeline = "quarantine-write";

    /// <summary>Polly pipeline guarding writes of the quality record under <c>silver/_quality/</c> (R3.9).</summary>
    public const string QualityWritePipeline = "quality-write";

    /// <summary>
    /// Registers the data-account <see cref="BlobServiceClient"/> (keyed
    /// <see cref="DataStorageKeys.DataStorage"/> — distinct from the schema-registry client; ADR
    /// 0005, docs/contracts.md "Shared configuration" §5.1), its resilience pipeline, and
    /// <see cref="IDatasetReader"/>/<see cref="ISilverWriter"/>.
    ///
    /// <see cref="DataStorageSettings"/> is validated via the options pattern with
    /// <c>ValidateOnStart()</c>: a missing/invalid configuration throws during host start
    /// (<c>IHost.StartAsync</c>), not lazily on the first message or warmup trigger.
    /// </summary>
    public static IServiceCollection AddDataStorage(
        this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<DataStorageSettings>()
            .Configure(options =>
            {
                var resolved = DataStorageSettings.Resolve(configuration);
                options.Mode = resolved.Mode;
                options.ConnectionString = resolved.ConnectionString;
                options.AccountUrl = resolved.AccountUrl;
                options.BronzeContainer = resolved.BronzeContainer;
                options.SilverContainer = resolved.SilverContainer;
                options.QuarantineContainer = resolved.QuarantineContainer;
            })
            .ValidateOnStart();

        // Retry disabled (MaxRetries=0) so Polly owns all retry logic (research.md §3).
        services.AddKeyedSingleton(DataStorageKeys.DataStorage, (sp, _) =>
        {
            var settings = sp.GetRequiredService<IOptions<DataStorageSettings>>().Value;
            var options = new BlobClientOptions { Retry = { MaxRetries = 0 } };
            return settings.Mode == StorageMode.Local
                ? new BlobServiceClient(settings.ConnectionString, options)
                : new BlobServiceClient(new Uri(settings.AccountUrl!), new DefaultAzureCredential(), options);
        });

        // Polly v8 resilience pipeline for ADLS transient fault retry (research.md §3).
        // MaxRetryAttempts=2 = 3 total attempts (1 initial + 2 retries); Azure SDK MaxRetries=0
        // avoids multiplicative retries.
        services.AddResiliencePipeline("adls-read", pipeline =>
            pipeline.AddRetry(new RetryStrategyOptions
            {
                MaxRetryAttempts = 2,
                Delay = TimeSpan.FromSeconds(2),
                BackoffType = DelayBackoffType.Exponential,
                UseJitter = true,
                MaxDelay = TimeSpan.FromSeconds(30),
                ShouldHandle = new PredicateBuilder()
                    .Handle<IOException>()
                    .Handle<RequestFailedException>(ex =>
                        ex.Status is 429 or 500 or 503 or 408),
            }));

        // Write pipelines (spec 003): same retry shape as adls-read. 404 and 412 are not transient
        // (412 is a lost ETag race the caller re-reads) so they are never retried.
        services.AddResiliencePipeline(StateWritePipeline, pipeline => pipeline.AddWriteRetry());
        services.AddResiliencePipeline(QuarantineWritePipeline, pipeline => pipeline.AddWriteRetry());
        services.AddResiliencePipeline(QualityWritePipeline, pipeline => pipeline.AddWriteRetry());

        services.AddScoped<IDatasetReader>(sp =>
        {
            var blobClient = sp.GetRequiredKeyedService<BlobServiceClient>(DataStorageKeys.DataStorage);
            var pipelineProvider = sp.GetRequiredService<ResiliencePipelineProvider<string>>();
            return new AdlsDatasetReader(blobClient, pipelineProvider,
                sp.GetRequiredService<ILogger<AdlsDatasetReader>>());
        });
        services.AddScoped<ISilverWriter>(sp =>
        {
            var blobClient = sp.GetRequiredKeyedService<BlobServiceClient>(DataStorageKeys.DataStorage);
            var settings = sp.GetRequiredService<IOptions<DataStorageSettings>>().Value;
            return new SilverWriter(blobClient, settings.SilverContainer,
                sp.GetRequiredService<ILogger<SilverWriter>>());
        });

        // The vendored quarantine-record contract is loaded here, eagerly, so a missing or stale copy
        // fails host start rather than the first rejected file (R3.7b).
        var quarantineContract = VendoredContractValidator.FromEmbeddedResource(
            typeof(QuarantineWriter).Assembly, QuarantineWriter.EmbeddedResourceName, QuarantineWriter.ExpectedSchemaId);
        services.AddScoped<IQuarantineWriter>(sp =>
        {
            var blobClient = sp.GetRequiredKeyedService<BlobServiceClient>(DataStorageKeys.DataStorage);
            var settings = sp.GetRequiredService<IOptions<DataStorageSettings>>().Value;
            return new QuarantineWriter(blobClient, settings.QuarantineContainer, quarantineContract,
                sp.GetRequiredService<ResiliencePipelineProvider<string>>(),
                sp.GetRequiredService<ILogger<QuarantineWriter>>());
        });

        // The quality record schema is loaded eagerly too (R3.9, brief FR-13).
        var qualityContract = VendoredContractValidator.FromEmbeddedResource(
            typeof(QualityRecordWriter).Assembly, QualityRecordWriter.EmbeddedResourceName, QualityRecordWriter.ExpectedSchemaId);
        services.AddScoped<IQualityRecordWriter>(sp =>
        {
            var blobClient = sp.GetRequiredKeyedService<BlobServiceClient>(DataStorageKeys.DataStorage);
            var settings = sp.GetRequiredService<IOptions<DataStorageSettings>>().Value;
            return new QualityRecordWriter(blobClient, settings.SilverContainer, qualityContract,
                sp.GetRequiredService<ResiliencePipelineProvider<string>>(),
                sp.GetRequiredService<ILogger<QualityRecordWriter>>());
        });

        // Idempotency state under silver/_state/ (R3.10): claim lease and source-busy settings are validated at
        // host start, including the lease against host.json's functionTimeout.
        services.AddProcessingStateSettings(configuration);
        services.AddScoped<IProcessingStateStore>(sp =>
        {
            var blobClient = sp.GetRequiredKeyedService<BlobServiceClient>(DataStorageKeys.DataStorage);
            var storage = sp.GetRequiredService<IOptions<DataStorageSettings>>().Value;
            var state = sp.GetRequiredService<IOptions<ProcessingStateSettings>>().Value;
            return new BlobProcessingStateStore(blobClient, storage.SilverContainer, state.ClaimLease,
                sp.GetService<TimeProvider>() ?? TimeProvider.System,
                sp.GetRequiredService<ResiliencePipelineProvider<string>>(),
                sp.GetRequiredService<ILogger<BlobProcessingStateStore>>());
        });

        // Source class by vendor (R3.9, research D10); a bad value fails host start.
        services.AddOptions<SourceClassSettings>()
            .Configure(options => options.Classes = SourceClassSettings.Resolve(configuration).Classes)
            .ValidateOnStart();
        services.AddSingleton(sp => new QualityAssessor(
            sp.GetRequiredService<IOptions<SourceClassSettings>>().Value.ClassFor));

        return services;
    }

    /// <summary>
    /// Registers the schema-registry <see cref="BlobServiceClient"/> (unkeyed — a separate
    /// storage account from the data-storage client above; keying rationale at
    /// <see cref="DataStorageKeys"/>), its resilience pipeline, and <see cref="ISchemaRegistry"/>.
    ///
    /// <see cref="SchemaRegistrySettings"/> is validated via the options pattern with
    /// <c>ValidateOnStart()</c>: a missing/invalid configuration throws during host start, not
    /// lazily on the first message or warmup trigger.
    /// </summary>
    public static IServiceCollection AddSchemaRegistry(
        this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<SchemaRegistrySettings>()
            .Configure(options =>
            {
                var resolved = SchemaRegistrySettings.Resolve(configuration);
                options.Mode = resolved.Mode;
                options.ConnectionString = resolved.ConnectionString;
                options.AccountName = resolved.AccountName;
                options.Container = resolved.Container;
            })
            .ValidateOnStart();

        // Unkeyed and registered independently of AddDataStorage's keyed client above — the two
        // storage accounts are never conflated, whichever order these two methods are called in.
        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<IOptions<SchemaRegistrySettings>>().Value;
            var options = new BlobClientOptions { Retry = { MaxRetries = 0 } };
            return settings.Mode == StorageMode.Local
                ? new BlobServiceClient(settings.ConnectionString, options)
                : new BlobServiceClient(
                    new Uri($"https://{settings.AccountName}.blob.core.windows.net"),
                    new DefaultAzureCredential(), options);
        });

        // Polly v8 resilience pipeline for Schema Registry transient fault retry (research.md
        // §4). 404 (blob not found = unknown schema) is NOT in ShouldHandle — propagates
        // immediately as UnknownSchemaException.
        services.AddResiliencePipeline("schema-registry-read", pipeline =>
            pipeline.AddRetry(new RetryStrategyOptions
            {
                MaxRetryAttempts = 2,
                Delay = TimeSpan.FromSeconds(2),
                BackoffType = DelayBackoffType.Exponential,
                UseJitter = true,
                MaxDelay = TimeSpan.FromSeconds(30),
                ShouldHandle = new PredicateBuilder()
                    .Handle<IOException>()
                    .Handle<RequestFailedException>(ex =>
                        ex.Status is 429 or 500 or 503 or 408),
            }));

        services.AddSingleton<ISchemaRegistry>(sp =>
        {
            var blobClient = sp.GetRequiredService<BlobServiceClient>();
            var settings = sp.GetRequiredService<IOptions<SchemaRegistrySettings>>().Value;
            var pipelineProvider = sp.GetRequiredService<ResiliencePipelineProvider<string>>();
            return new BlobSchemaRegistry(blobClient, settings.Container, pipelineProvider,
                sp.GetRequiredService<ILogger<BlobSchemaRegistry>>());
        });

        return services;
    }

    /// <summary>
    /// Registers <see cref="IDatasetEventValidator"/> (R3.7b). Constructs
    /// <see cref="DatasetAvailableEventValidator"/> here — before registering it — so the vendored
    /// schema's load, parse and <c>$id</c> check happen now, synchronously, as a direct side
    /// effect of calling this method. A type-mapped <c>AddSingleton&lt;IDatasetEventValidator,
    /// DatasetAvailableEventValidator&gt;()</c> would defer construction (and therefore the
    /// schema check) until something resolves <see cref="IDatasetEventValidator"/> — in
    /// production, that is <c>ProcessDatasetFunction</c>, constructed by DI on the first inbound
    /// message. The resulting <see cref="ServiceDescriptor"/> carries the already-built instance
    /// (<see cref="ServiceDescriptor.ImplementationInstance"/> set, not
    /// <see cref="ServiceDescriptor.ImplementationType"/>) — that difference is what
    /// distinguishes "eager" from "lazy" here and is asserted directly in
    /// DatasetAvailableEventValidatorEagerLoadingTests.
    /// </summary>
    public static IServiceCollection AddDatasetEventValidator(this IServiceCollection services)
    {
        var validator = new DatasetAvailableEventValidator();
        return services.AddSingleton<IDatasetEventValidator>(validator);
    }

    /// <summary>
    /// Adds the shared write-retry strategy: 2 retries, exponential backoff with jitter, transient
    /// failures only (<see cref="IOException"/>, HTTP 408/429/500/503). <paramref name="delay"/>
    /// exists so tests can run the strategy without waiting; production uses the 2 s default.
    /// </summary>
    internal static ResiliencePipelineBuilder AddWriteRetry(
        this ResiliencePipelineBuilder builder, TimeSpan? delay = null) =>
        builder.AddRetry(new RetryStrategyOptions
        {
            MaxRetryAttempts = 2,
            Delay = delay ?? TimeSpan.FromSeconds(2),
            BackoffType = DelayBackoffType.Exponential,
            UseJitter = true,
            MaxDelay = TimeSpan.FromSeconds(30),
            ShouldHandle = new PredicateBuilder()
                .Handle<IOException>()
                .Handle<RequestFailedException>(ex => ex.Status is 429 or 500 or 503 or 408),
        });
}

