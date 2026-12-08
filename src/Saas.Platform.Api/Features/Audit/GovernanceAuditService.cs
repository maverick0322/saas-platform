using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Saas.Platform.Api.Domain;
using Saas.Platform.Api.Persistence;

namespace Saas.Platform.Api.Features.Audit;

public sealed record GovernanceAuditItemDto(
    Guid Id,
    Guid? TenantId,
    string? TenantPublicId,
    string? TenantName,
    string EventType,
    Guid ActorSubjectId,
    string Summary,
    string OccurredAtGmt6);

public sealed record GovernanceAuditPageDto(
    IReadOnlyList<GovernanceAuditItemDto> Items,
    int Page,
    int PageSize,
    long TotalCount,
    int TotalPages);

public sealed class GovernanceAuditService(
    PlatformDbContext dbContext,
    TimeProvider timeProvider,
    ILogger<GovernanceAuditService> logger)
{
    private static readonly TimeSpan Gmt6Offset = TimeSpan.FromHours(-6);

    public async Task RecordAsync(
        Guid? tenantId,
        string? tenantPublicId,
        string? tenantName,
        string eventType,
        Guid actorSubjectId,
        string summary,
        CancellationToken cancellationToken)
    {
        try
        {
            var entry = new GovernanceAuditEvent
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                TenantPublicId = Truncate(tenantPublicId, GovernanceAuditEvent.TenantPublicIdMaxLength),
                TenantName = Truncate(tenantName, GovernanceAuditEvent.TenantNameMaxLength),
                EventType = Truncate(eventType, GovernanceAuditEvent.EventTypeMaxLength) ?? "UNKNOWN",
                ActorSubjectId = actorSubjectId,
                Summary = Truncate(summary, GovernanceAuditEvent.SummaryMaxLength) ?? string.Empty,
                OccurredAtUtc = timeProvider.GetUtcNow(),
            };

            dbContext.GovernanceAuditEvents.Add(entry);
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Failed to persist governance audit event {EventType} for tenant {TenantId}.", eventType, tenantId);
        }
    }

    public async Task<GovernanceAuditPageDto> ListAsync(
        Guid? tenantId,
        string? eventType,
        int page,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var query = dbContext.GovernanceAuditEvents.AsNoTracking();

        if (tenantId.HasValue && tenantId.Value != Guid.Empty)
        {
            query = query.Where(e => e.TenantId == tenantId.Value);
        }

        if (!string.IsNullOrWhiteSpace(eventType))
        {
            var normalizedType = eventType.Trim();
            query = query.Where(e => e.EventType == normalizedType);
        }

        var totalCount = await query.LongCountAsync(cancellationToken);
        var totalPages = totalCount == 0
            ? 0
            : (int)Math.Min(int.MaxValue, (totalCount + pageSize - 1L) / pageSize);

        var offset = (page - 1) * pageSize;
        var rows = totalCount == 0 || offset >= totalCount
            ? []
            : await query
                .OrderByDescending(e => e.OccurredAtUtc)
                .ThenByDescending(e => e.Id)
                .Skip(offset)
                .Take(pageSize)
                .ToListAsync(cancellationToken);

        var items = rows
            .Select(e => new GovernanceAuditItemDto(
                e.Id,
                e.TenantId,
                e.TenantPublicId,
                e.TenantName,
                e.EventType,
                e.ActorSubjectId,
                e.Summary,
                e.OccurredAtUtc.ToOffset(Gmt6Offset).ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture)))
            .ToArray();

        return new GovernanceAuditPageDto(items, page, pageSize, totalCount, totalPages);
    }

    private static string? Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength];
    }
}
