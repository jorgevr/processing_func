using DatasetProcessingFunction.Domain.Services;
using DatasetProcessingFunction.Infrastructure.Configuration;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace DatasetProcessingFunction.UnitTests.Infrastructure.Configuration;

/// <summary>T088: <c>FUTURE_TIMESTAMP_TOLERANCE_MINUTES</c> (R3.4, research D7).</summary>
public sealed class ValidationSettingsTests
{
    private const string Key = "FUTURE_TIMESTAMP_TOLERANCE_MINUTES";

    private static IConfiguration Config(string? value) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(value is null
                ? new Dictionary<string, string?>()
                : new Dictionary<string, string?> { [Key] = value })
            .Build();

    private static IHost BuildHost(string? value) =>
        new HostBuilder()
            .ConfigureServices(services => services.AddValidationSettings(Config(value)))
            .Build();

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void Resolve_Unset_DefaultsToZero(string? value) =>
        ValidationSettings.Resolve(Config(value)).FutureTimestampToleranceMinutes.Should().Be(0);

    [Theory]
    [InlineData("0", 0)]
    [InlineData("5", 5)]
    [InlineData(" 30 ", 30)]
    public void Resolve_NonNegativeInteger_IsTaken(string value, int expected) =>
        ValidationSettings.Resolve(Config(value)).FutureTimestampToleranceMinutes.Should().Be(expected);

    [Theory]
    [InlineData("-1")]
    [InlineData("abc")]
    [InlineData("1.5")]
    [InlineData("2,5")]
    [InlineData("1e1")]
    public void Resolve_NegativeNonNumericOrFractional_Throws_NamingTheKey(string value)
    {
        var act = () => ValidationSettings.Resolve(Config(value));

        act.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain(Key);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("abc")]
    [InlineData("1.5")]
    public async Task StartAsync_BadValue_FailsHostStart_NotTheFirstMessage(string value)
    {
        using var host = BuildHost(value);

        var thrown = await Record.ExceptionAsync(() => host.StartAsync());

        thrown.Should().NotBeNull("a bad tolerance must fail host start, not the first message");
        var messages = new List<string>();
        for (var e = thrown; e is not null; e = e.InnerException) messages.Add(e.Message);
        string.Join(" | ", messages).Should().Contain(Key);
    }

    [Fact]
    public async Task StartAsync_DefaultsToZero_AndFlowsIntoTheRegisteredValidator()
    {
        using var host = BuildHost(null);
        await host.StartAsync();

        host.Services.GetRequiredService<IOptions<ValidationSettings>>().Value
            .FutureTimestampToleranceMinutes.Should().Be(0);
        host.Services.GetRequiredService<DataQualityValidator>().FutureToleranceMinutes.Should().Be(0);
        await host.StopAsync();
    }

    [Fact]
    public async Task StartAsync_ValidatorRegisteredBeforehand_IsReplacedByTheConfiguredOne()
    {
        using var host = new HostBuilder()
            .ConfigureServices(services =>
            {
                services.AddSingleton<DataQualityValidator>();
                services.AddValidationSettings(Config("9"));
            })
            .Build();
        await host.StartAsync();

        host.Services.GetRequiredService<DataQualityValidator>().FutureToleranceMinutes.Should().Be(9);
        await host.StopAsync();
    }

    [Fact]
    public async Task StartAsync_ConfiguredTolerance_FlowsIntoTheRegisteredValidator()
    {
        using var host = BuildHost("7");
        await host.StartAsync();

        host.Services.GetRequiredService<DataQualityValidator>().FutureToleranceMinutes.Should().Be(7);
        await host.StopAsync();
    }
}
