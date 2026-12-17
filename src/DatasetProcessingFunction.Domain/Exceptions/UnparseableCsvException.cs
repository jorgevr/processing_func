namespace DatasetProcessingFunction.Domain.Exceptions;

/// <summary>
/// Thrown by <see cref="DatasetProcessingFunction.Domain.Services.CsvParserService"/> when the CSV is
/// structurally broken (for example an unterminated quoted field). The whole file is quarantined as
/// <c>UNPARSEABLE_CSV</c>; the message carries the underlying parser message.
/// </summary>
public sealed class UnparseableCsvException : Exception
{
    public UnparseableCsvException(string message, Exception? innerException = null)
        : base(message, innerException) { }
}
