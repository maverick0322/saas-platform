using Saas.Platform.Api.Domain;
using Saas.Platform.Api.Features.Tenants.GetTenantById;
using Saas.Platform.Api.Persistence;

namespace Saas.Platform.Api.Features.Tenants.UpdateTenantQuota;

public sealed record UpdateTenantQuotaCommand(
    Guid TenantId,
    int? MaxActiveAccounts,
    Guid ExpectedConcurrencyStamp);

public enum UpdateTenantQuotaStatus
{
    Updated = 0,
    NoChange = 1,
    NotFound = 2,
    ValidationFailed = 3,
    ReductionNotSupported = 4,
    ConcurrencyConflict = 5,
    ExceedsPlanLimit = 6
}

public sealed record UpdateTenantQuotaResult(
    UpdateTenantQuotaStatus Status,
    TenantDetails? Tenant = null,
    IReadOnlyList<TenantValidationError>? ValidationErrors = null);

public sealed class UpdateTenantQuotaHandler(
    PlatformDbContext dbContext,
    TimeProvider timeProvider)
{
    public async Task<UpdateTenantQuotaResult> HandleAsync(
        UpdateTenantQuotaCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (command.TenantId == Guid.Empty)
        {
            return new UpdateTenantQuotaResult(UpdateTenantQuotaStatus.NotFound);
        }

        var tenant = await TenantLifecyclePersistence.FindTenantForUpdateAsync(dbContext, command.TenantId, cancellationToken);
        if (tenant is null)
        {
            return new UpdateTenantQuotaResult(UpdateTenantQuotaStatus.NotFound);
        }

        if (!TenantLifecyclePersistence.TryBindExpectedStamp(dbContext, tenant, command.ExpectedConcurrencyStamp))
        {
            return new UpdateTenantQuotaResult(UpdateTenantQuotaStatus.ConcurrencyConflict);
        }

        int? planMaxActiveAccounts = null;
        if (tenant.PlanId.HasValue)
        {
            var assignedPlan = await TenantLifecyclePersistence.FindPlanByIdAsync(dbContext, tenant.PlanId.Value, cancellationToken);
            if (assignedPlan is not null)
            {
                planMaxActiveAccounts = assignedPlan.MaxActiveAccounts;
            }
        }

        var nowUtc = timeProvider.GetUtcNow();
        if (!tenant.TryUpdateQuota(
                command.MaxActiveAccounts,
                nowUtc,
                out var domainStatus,
                out var validationErrors,
                planMaxActiveAccounts))
        {
            var mappedStatus = domainStatus switch
            {
                TenantQuotaUpdateStatus.ReductionNotSupported => UpdateTenantQuotaStatus.ReductionNotSupported,
                TenantQuotaUpdateStatus.ExceedsPlanLimit => UpdateTenantQuotaStatus.ExceedsPlanLimit,
                _ => UpdateTenantQuotaStatus.ValidationFailed
            };

            return new UpdateTenantQuotaResult(mappedStatus, ValidationErrors: validationErrors);
        }

        var changed = domainStatus == TenantQuotaUpdateStatus.Updated;
        if (changed && !await TenantLifecyclePersistence.TrySaveChangesWithConcurrencyAsync(dbContext, cancellationToken))
        {
            return new UpdateTenantQuotaResult(UpdateTenantQuotaStatus.ConcurrencyConflict);
        }

        var details = await TenantLifecyclePersistence.LoadDetailsAsync(dbContext, tenant, nowUtc, cancellationToken);
        return new UpdateTenantQuotaResult(
            changed ? UpdateTenantQuotaStatus.Updated : UpdateTenantQuotaStatus.NoChange,
            details);
    }
}
