using System.Diagnostics;
using System.Text.RegularExpressions;
using DatasetProcessingFunction.Domain.Telemetry;
using FluentAssertions;

namespace DatasetProcessingFunction.UnitTests;

/// <summary>
/// Regression for the static-initializer cycle: a ShouldListenTo lambda that reads
/// DatasetActivitySource.Source runs during that type's own initialization and throws.
/// xUnit shares one process, so a fresh initializer cannot be guaranteed; the source scan is the order-independent guard.
/// </summary>
public sealed class ActivityListenerHygieneTests
{
    [Fact]
    public void ConstantMatchesTheProductionSourceName() =>
        TestActivitySourceNames.Processing.Should().Be("DatasetProcessingFunction");

    [Fact]
    public void ListenerRegisteredWithConstant_ReceivesActivitiesFromDatasetActivitySource()
    {
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == TestActivitySourceNames.Processing,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
        };
        ActivitySource.AddActivityListener(listener);

        using var activity = DatasetActivitySource.Source.StartActivity("hygiene");

        activity.Should().NotBeNull();
    }

    [Fact]
    public void NoShouldListenToLambdaReferencesDatasetActivitySource()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "UnitTests")) &&
               !File.Exists(Path.Combine(dir.FullName, "DatasetProcessingFunction.UnitTests.csproj")))
        {
            dir = dir.Parent;
        }

        dir.Should().NotBeNull("the test project directory must be found");
        var self = Path.GetFileName(typeof(ActivityListenerHygieneTests).Name);
        var offenders = Directory.EnumerateFiles(dir!.FullName, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") &&
                        !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}") &&
                        !Path.GetFileName(f).StartsWith(self, StringComparison.Ordinal))
            .Where(f => File.ReadLines(f).Any(l => !l.TrimStart().StartsWith("//") && Regex.IsMatch(l, @"ShouldListenTo.*DatasetActivitySource")))
            .ToList();

        offenders.Should().BeEmpty();
    }
}
