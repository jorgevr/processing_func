using DatasetProcessingFunction.Infrastructure.Configuration;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace DatasetProcessingFunction.UnitTests.Infrastructure.Configuration;

/// <summary>T102 (R3.10): claim lease, source-busy delay and reschedule limit, validated at host start.</summary>
public sealed class ProcessingStateSettingsTests : IDisposable
{
    private const string Lease = "SOURCE_CLAIM_LEASE_SECONDS";
    private const string Delay = "SOURCE_BUSY_RETRY_DELAY_SECONDS";
    private const string Max = "SOURCE_BUSY_MAX_RESCHEDULES";

    private readonly string _dir = Directory.CreateTempSubdirectory("hostjson").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string HostJson(string? functionTimeout)
    {
        var path = Path.Combine(_dir, $"{Guid.NewGuid():N}.json");
        File.WriteAllText(path, functionTimeout is null
            ? """{ "version": "2.0" }"""
            : $$"""{ "version": "2.0", "functionTimeout": "{{functionTimeout}}" }""");
        return path;
    }

    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value))
            .Build();

    private static IHost BuildHost(IConfiguration config, string hostJsonPath) =>
        new HostBuilder()
            .ConfigureServices(s => s.AddProcessingStateSettings(config, hostJsonPath))
            .Build();

    private static string Flatten(Exception? e)
    {
        var messages = new List<string>();
        for (; e is not null; e = e.InnerException) messages.Add(e.Message);
        return string.Join(" | ", messages);
    }

    [Fact]
    public void Defaults_Are300Seconds_30SecondDelay_10Reschedules()
    {
        var s = ProcessingStateSettings.Resolve(Config());

        s.ClaimLeaseSeconds.Should().Be(300);
        s.BusyRetryDelaySeconds.Should().Be(30);
        s.BusyMaxReschedules.Should().Be(10);
    }

    [Fact]
    public void Resolve_TakesConfiguredIntegers()
    {
        var s = ProcessingStateSettings.Resolve(Config((Lease, "120"), (Delay, "5"), (Max, "3")));

        (s.ClaimLeaseSeconds, s.BusyRetryDelaySeconds, s.BusyMaxReschedules).Should().Be((120, 5, 3));
    }

    [Theory]
    [InlineData(Lease, "abc")]
    [InlineData(Lease, "300.5")]
    [InlineData(Lease, "29")]
    [InlineData(Delay, "0")]
    [InlineData(Delay, "-3")]
    [InlineData(Delay, "1.5")]
    [InlineData(Max, "0")]
    [InlineData(Max, "ten")]
    public void Resolve_BadValue_Throws_NamingTheKey(string key, string value)
    {
        var act = () => ProcessingStateSettings.Resolve(Config((key, value)));

        act.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain(key);
    }

    [Fact]
    public async Task StartAsync_LeaseGreaterThanFunctionTimeout_Starts()
    {
        using var host = BuildHost(Config((Lease, "300")), HostJson("00:04:00"));

        await host.StartAsync();

        host.Services.GetRequiredService<IOptions<ProcessingStateSettings>>().Value.ClaimLeaseSeconds.Should().Be(300);
    }

    [Theory]
    [InlineData("240")] // equal to functionTimeout 00:04:00
    [InlineData("100")] // below it
    public async Task StartAsync_LeaseNotGreaterThanFunctionTimeout_FailsHostStart(string lease)
    {
        using var host = BuildHost(Config((Lease, lease)), HostJson("00:04:00"));

        var thrown = await Record.ExceptionAsync(() => host.StartAsync());

        thrown.Should().NotBeNull("a lease that can expire mid-run must fail host start, not the first message");
        Flatten(thrown).Should().Contain(Lease).And.Contain("functionTimeout");
    }

    [Fact]
    public async Task StartAsync_NonIntegerLease_FailsHostStart()
    {
        using var host = BuildHost(Config((Lease, "5m")), HostJson("00:04:00"));

        var thrown = await Record.ExceptionAsync(() => host.StartAsync());

        Flatten(thrown).Should().Contain(Lease);
    }

    [Fact]
    public async Task StartAsync_HostJsonWithoutFunctionTimeout_FailsHostStart()
    {
        using var host = BuildHost(Config(), HostJson(null));

        var thrown = await Record.ExceptionAsync(() => host.StartAsync());

        thrown.Should().NotBeNull();
        Flatten(thrown).Should().Contain("functionTimeout");
    }

    [Fact]
    public async Task StartAsync_MissingHostJson_FailsHostStart()
    {
        using var host = BuildHost(Config(), Path.Combine(_dir, "nope.json"));

        var thrown = await Record.ExceptionAsync(() => host.StartAsync());

        Flatten(thrown).Should().Contain("host.json");
    }

    [Fact]
    public void ShippedHostJson_SetsAFunctionTimeout_BelowTheDefaultLease_AndBelowMaxAutoRenew()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "host.json");
        File.Exists(path).Should().BeTrue("the Functions host.json is copied next to the test assembly");

        var timeout = ProcessingStateSettingsValidator.ReadFunctionTimeout(path);

        timeout.Should().Be(TimeSpan.FromMinutes(4));
        timeout.Should().BeLessThan(TimeSpan.FromSeconds(300));
        timeout.Should().BeLessThan(TimeSpan.FromMinutes(5)); // maxAutoRenewDuration
    }
}
