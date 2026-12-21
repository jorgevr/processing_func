using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace DatasetProcessingFunction.Infrastructure.Configuration;

/// <summary>
/// Claim and source-busy settings (spec 003 R3.10, FR-036b). Each is an integer; anything else fails host
/// start. The lease must also exceed the <c>functionTimeout</c> of the deployed <c>host.json</c>, so a claim
/// cannot expire while its own run is still allowed to write.
/// </summary>
public sealed class ProcessingStateSettings
{
    public const string LeaseKey = "SOURCE_CLAIM_LEASE_SECONDS";
    public const string RetryDelayKey = "SOURCE_BUSY_RETRY_DELAY_SECONDS";
    public const string MaxReschedulesKey = "SOURCE_BUSY_MAX_RESCHEDULES";

    public const int MinimumLeaseSeconds = 30;

    public int ClaimLeaseSeconds { get; set; } = 300;
    public int BusyRetryDelaySeconds { get; set; } = 30;
    public int BusyMaxReschedules { get; set; } = 10;

    public TimeSpan ClaimLease => TimeSpan.FromSeconds(ClaimLeaseSeconds);

    /// <exception cref="InvalidOperationException">A value is not an integer, or is below its minimum.</exception>
    public static ProcessingStateSettings Resolve(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var defaults = new ProcessingStateSettings();
        return new ProcessingStateSettings
        {
            ClaimLeaseSeconds = Read(configuration, LeaseKey, defaults.ClaimLeaseSeconds, MinimumLeaseSeconds),
            BusyRetryDelaySeconds = Read(configuration, RetryDelayKey, defaults.BusyRetryDelaySeconds, 1),
            BusyMaxReschedules = Read(configuration, MaxReschedulesKey, defaults.BusyMaxReschedules, 1),
        };
    }

    private static int Read(IConfiguration configuration, string key, int fallback, int minimum)
    {
        var raw = configuration[key];
        if (string.IsNullOrWhiteSpace(raw))
            return fallback;

        if (!int.TryParse(raw.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value < minimum)
            throw new InvalidOperationException($"{key} must be a whole number of at least {minimum}; got '{raw}'.");

        return value;
    }
}

/// <summary>Rejects a claim lease that is not greater than the <c>functionTimeout</c> in <c>host.json</c>.</summary>
public sealed class ProcessingStateSettingsValidator(string hostJsonPath) : IValidateOptions<ProcessingStateSettings>
{
    public ValidateOptionsResult Validate(string? name, ProcessingStateSettings options)
    {
        TimeSpan timeout;
        try
        {
            timeout = ReadFunctionTimeout(hostJsonPath);
        }
        catch (InvalidOperationException ex)
        {
            return ValidateOptionsResult.Fail(ex.Message);
        }

        return options.ClaimLease > timeout
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(
                $"{ProcessingStateSettings.LeaseKey} ({options.ClaimLeaseSeconds} s) must be greater than the " +
                $"functionTimeout in host.json ({timeout}).");
    }

    /// <exception cref="InvalidOperationException">The file is missing, unreadable, or has no valid functionTimeout.</exception>
    public static TimeSpan ReadFunctionTimeout(string hostJsonPath)
    {
        if (!File.Exists(hostJsonPath))
            throw new InvalidOperationException($"host.json not found at '{hostJsonPath}'; cannot check functionTimeout.");

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(hostJsonPath));
            if (doc.RootElement.TryGetProperty("functionTimeout", out var value)
                && value.ValueKind == JsonValueKind.String
                && TimeSpan.TryParse(value.GetString(), CultureInfo.InvariantCulture, out var timeout))
            {
                return timeout;
            }
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"host.json at '{hostJsonPath}' is not valid JSON: {ex.Message}");
        }

        throw new InvalidOperationException(
            $"host.json at '{hostJsonPath}' must set functionTimeout so {ProcessingStateSettings.LeaseKey} can be checked against it.");
    }

    /// <summary>The deployed <c>host.json</c>: the script root the Functions host sets, else beside the worker.</summary>
    public static string DefaultHostJsonPath()
    {
        var root = Environment.GetEnvironmentVariable("AzureWebJobsScriptRoot");
        if (!string.IsNullOrWhiteSpace(root) && File.Exists(Path.Combine(root, "host.json")))
            return Path.Combine(root, "host.json");

        return Path.Combine(AppContext.BaseDirectory, "host.json");
    }
}

public static class ProcessingStateSettingsExtensions
{
    /// <summary>
    /// Registers <see cref="ProcessingStateSettings"/> with <c>ValidateOnStart()</c>: a bad value or a lease not
    /// greater than <c>functionTimeout</c> fails host start, not the first message.
    /// </summary>
    public static IServiceCollection AddProcessingStateSettings(
        this IServiceCollection services, IConfiguration configuration, string? hostJsonPath = null)
    {
        services.AddOptions<ProcessingStateSettings>()
            .Configure(options =>
            {
                var resolved = ProcessingStateSettings.Resolve(configuration);
                options.ClaimLeaseSeconds = resolved.ClaimLeaseSeconds;
                options.BusyRetryDelaySeconds = resolved.BusyRetryDelaySeconds;
                options.BusyMaxReschedules = resolved.BusyMaxReschedules;
            })
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<ProcessingStateSettings>>(
            new ProcessingStateSettingsValidator(hostJsonPath ?? ProcessingStateSettingsValidator.DefaultHostJsonPath()));
        return services;
    }
}
