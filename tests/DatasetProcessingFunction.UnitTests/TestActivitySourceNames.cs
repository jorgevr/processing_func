namespace DatasetProcessingFunction.UnitTests;

/// <summary>
/// Name of the production ActivitySource, as a literal. Test <c>ActivityListener.ShouldListenTo</c>
/// lambdas must compare against this constant and never touch <c>DatasetActivitySource</c>:
/// constructing the ActivitySource calls every registered listener while the static field is still null.
/// </summary>
internal static class TestActivitySourceNames
{
    public const string Processing = "DatasetProcessingFunction";
}
