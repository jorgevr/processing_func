using System.Globalization;
using DatasetProcessingFunction.Domain.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace DatasetProcessingFunction.Infrastructure.Configuration;

/// <summary>
/// Row-validation settings (spec 003 R3.4, research D7). <c>FUTURE_TIMESTAMP_TOLERANCE_MINUTES</c> is an
/// integer of at least 0 (default 0); anything else fails host start, not the first message.
/// </summary>
public sealed class ValidationSettings
{
    public const string FutureToleranceKey = "FUTURE_TIMESTAMP_TOLERANCE_MINUTES";

    /// <summary>A timestamp later than processing time plus this many minutes is <c>TIMESTAMP_OUT_OF_RANGE</c>.</summary>
    public int FutureTimestampToleranceMinutes { get; set; }

    /// <exception cref="InvalidOperationException">The value is negative, fractional or not a number.</exception>
    public static ValidationSettings Resolve(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var raw = configuration[FutureToleranceKey];
        if (string.IsNullOrWhiteSpace(raw))
            return new ValidationSettings();

        if (!int.TryParse(raw.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var minutes))
        {
            throw new InvalidOperationException(
                $"{FutureToleranceKey} must be a whole number of minutes, 0 or greater; got '{raw}'.");
        }

        return new ValidationSettings { FutureTimestampToleranceMinutes = minutes };
    }
}

/// <summary>DI registration of <see cref="ValidationSettings"/> and the validator that uses it.</summary>
public static class ValidationServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="ValidationSettings"/> with <c>ValidateOnStart()</c> and a
    /// <see cref="DataQualityValidator"/> built with the configured tolerance.
    /// </summary>
    public static IServiceCollection AddValidationSettings(
        this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<ValidationSettings>()
            .Configure(options =>
                options.FutureTimestampToleranceMinutes =
                    ValidationSettings.Resolve(configuration).FutureTimestampToleranceMinutes)
            .ValidateOnStart();

        services.AddSingleton(sp => new DataQualityValidator(
            sp.GetRequiredService<IOptions<ValidationSettings>>().Value.FutureTimestampToleranceMinutes));

        return services;
    }
}
