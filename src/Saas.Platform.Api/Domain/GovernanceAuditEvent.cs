namespace Saas.Platform.Api.Domain;

public sealed class GovernanceAuditEvent
{
    public const int TenantPublicIdMaxLength = 64;
    public const int TenantNameMaxLength = 200;
    public const int EventTypeMaxLength = 64;
    public const int SummaryMaxLength = 500;

    public Guid Id { get; set; }
    public Guid? TenantId { get; set; }
    public string? TenantPublicId { get; set; }
    public string? TenantName { get; set; }
    public string EventType { get; set; } = string.Empty;
    public Guid ActorSubjectId { get; set; }
    public string Summary { get; set; } = string.Empty;
    public DateTimeOffset OccurredAtUtc { get; set; }
}
