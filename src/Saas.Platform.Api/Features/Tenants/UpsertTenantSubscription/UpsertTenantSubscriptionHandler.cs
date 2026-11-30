using Saas.Platform.Api.Domain;
using Saas.Platform.Api.Features.Tenants.GetTenantSubscription;
using Saas.Platform.Api.Persistence;

namespace Saas.Platform.Api.Features.Tenants.UpsertTenantSubscription;

public sealed record UpsertTenantSubscriptionCommand(
    Guid TenantId,
    Guid PlanId,
    DateOnly? ValidFrom,
    DateOnly? ValidUntil,
    Guid ExpectedConcurrencyStamp);

public enum UpsertTenantSubscriptionStatus
{
    Updated = 0,
    NoChange = 1,
    TenantNotFound = 2,
    PlanNotFound = 3,
    ValidationFailed = 4,
    QuotaExceedsPlanLimit = 5,
    InvalidTenantQuota = 6,
    ConcurrencyConflict = 7
}

public sealed record UpsertTenantSubscriptionResult(
    UpsertTenantSubscriptionStatus Status,
    TenantSubscriptionDetails? Subscription = null,
    IReadOnlyList<TenantValidationError>? ValidationErrors = null);

public sealed class UpsertTenantSubscriptionHandler(
    PlatformDbContext dbContext,
    TimeProvider timeProvider)
{
    public async Task<UpsertTenantSubscriptionResult> HandleAsync(
        UpsertTenantSubscriptionCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (command.TenantId == Guid.Empty)
        {
            return new UpsertTenantSubscriptionResult(UpsertTenantSubscriptionStatus.TenantNotFound);
        }

        if (command.PlanId == Guid.Empty)
        {
            return new UpsertTenantSubscriptionResult(UpsertTenantSubscriptionStatus.PlanNotFound);
        }

        var tenant = await TenantLifecyclePersistence.FindTenantForUpdateAsync(dbContext, command.TenantId, cancellationToken);
        if (tenant is null)
        {
            return new UpsertTenantSubscriptionResult(UpsertTenantSubscriptionStatus.TenantNotFound);
        }

        if (!TenantLifecyclePersistence.TryBindExpectedStamp(dbContext, tenant, command.ExpectedConcurrencyStamp))
        {
            return new UpsertTenantSubscriptionResult(UpsertTenantSubscriptionStatus.ConcurrencyConflict);
        }

        var plan = await TenantLifecyclePersistence.FindPlanByIdAsync(dbContext, command.PlanId, cancellationToken);
        if (plan is null)
        {
            return new UpsertTenantSubscriptionResult(UpsertTenantSubscriptionStatus.PlanNotFound);
        }

        var nowUtc = timeProvider.GetUtcNow();
        if (!tenant.TryAssignCommercialConditions(
                plan,
                command.ValidFrom,
                command.ValidUntil,
                nowUtc,
                out var domainStatus,
                out var validationErrors))
        {
            var mappedStatus = domainStatus switch
            {
                TenantSubscriptionUpdateStatus.QuotaExceedsPlanLimit => UpsertTenantSubscriptionStatus.QuotaExceedsPlanLimit,
                TenantSubscriptionUpdateStatus.InvalidTenantQuota => UpsertTenantSubscriptionStatus.InvalidTenantQuota,
                _ => UpsertTenantSubscriptionStatus.ValidationFailed
            };

            return new UpsertTenantSubscriptionResult(mappedStatus, ValidationErrors: validationErrors);
        }

        var changed = domainStatus == TenantSubscriptionUpdateStatus.Updated;
        if (changed && !await TenantLifecyclePersistence.TrySaveChangesWithConcurrencyAsync(dbContext, cancellationToken))
        {
            return new UpsertTenantSubscriptionResult(UpsertTenantSubscriptionStatus.ConcurrencyConflict);
        }

        var details = TenantSubscriptionMapper.Map(tenant, plan, nowUtc);
        return new UpsertTenantSubscriptionResult(
            changed ? UpsertTenantSubscriptionStatus.Updated : UpsertTenantSubscriptionStatus.NoChange,
            details);
    }
}
