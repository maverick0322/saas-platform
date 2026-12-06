namespace Saas.Platform.Api.Domain;

internal sealed class ServiceDatabasePreparationEvidence
{
    public const string CurrentRevision = "six-services-v1";

    public Guid OperationId { get; private set; }
    public string Revision { get; private set; } = string.Empty;
    public DateTimeOffset ConfirmedAtUtc { get; private set; }
}
