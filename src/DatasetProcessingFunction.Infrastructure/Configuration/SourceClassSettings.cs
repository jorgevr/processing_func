using DatasetProcessingFunction.Domain.Services;
using Microsoft.Extensions.Configuration;

namespace DatasetProcessingFunction.Infrastructure.Configuration;

/// <summary>
/// Source class of each vendor, as the quality record states it (spec 003 R3.9, research D10). The default
/// maps <c>PVDAQ</c> to <c>historical-static</c>; configuration overrides or adds vendors under
/// <c>SourceClasses</c> (environment: <c>SourceClasses__PVDAQ=live-recoverable</c>). A vendor with no entry is
/// <c>historical-static</c>, the class of every source this service reads today. An unknown class fails host
/// start, not the first message.
/// </summary>
public sealed class SourceClassSettings
{
    public const string SectionName = "SourceClasses";

    public static readonly IReadOnlyList<string> KnownClasses =
        [QualityAssessor.HistoricalStatic, QualityAssessor.LiveRecoverable];

    /// <summary>Source class by vendor id (case-insensitive).</summary>
    public Dictionary<string, string> Classes { get; set; } = Defaults();

    /// <exception cref="InvalidOperationException">A configured class is not one of <see cref="KnownClasses"/>.</exception>
    public static SourceClassSettings Resolve(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var settings = new SourceClassSettings();
        foreach (var entry in configuration.GetSection(SectionName).GetChildren())
        {
            var value = entry.Value?.Trim();
            if (string.IsNullOrEmpty(value))
                continue;

            if (!KnownClasses.Contains(value, StringComparer.Ordinal))
            {
                throw new InvalidOperationException(
                    $"{SectionName}:{entry.Key} must be one of {string.Join(", ", KnownClasses)}; got '{value}'.");
            }

            settings.Classes[entry.Key] = value;
        }

        return settings;
    }

    /// <summary>The source class of <paramref name="vendor"/>.</summary>
    public string ClassFor(string vendor) =>
        Classes.TryGetValue(vendor, out var sourceClass) ? sourceClass : QualityAssessor.HistoricalStatic;

    private static Dictionary<string, string> Defaults() =>
        new(StringComparer.OrdinalIgnoreCase) { ["PVDAQ"] = QualityAssessor.HistoricalStatic };
}
