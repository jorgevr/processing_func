namespace DatasetProcessingFunction.Domain.Enums;

public enum ProcessingStatus
{
    Received,
    Parsing,
    Validating,
    Reconciling,
    Transforming,
    Writing,
    Completed,
    FileQuarantined,
    Failed
}
