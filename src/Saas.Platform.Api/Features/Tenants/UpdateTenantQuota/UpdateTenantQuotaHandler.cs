using Saas.Platform.Api.Domain;
using Saas.Platform.Api.Features.Tenants.GetTenantById;
using Saas.Platform.Api.Persistence;

namespace Saas.Platform.Api.Features.Tenants.UpdateTenantQuota;

public sealed record UpdateTenantQuotaCommand(
    Guid TenantId,
    int? MaxActiveAccounts,
    Guid? ExpectedConcurrencyStamp = null);

public enum UpdateTenantQuotaStatus
{
    Updated = 0,
    NoChange = 1,
    NotFound = 2,
    ValidationFailed = 3,
    ReductionNotSupported = 4,
    ConcurrencyConflict = 5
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

        if (!tenant.TryUpdateQuota(
                command.MaxActiveAccounts,
                timeProvider.GetUtcNow(),
                out var domainStatus,
                out var validationErrors))
        {
            var mappedStatus = domainStatus == TenantQuotaUpdateStatus.ReductionNotSupported
                ? UpdateTenantQuotaStatus.ReductionNotSupported
                : UpdateTenantQuotaStatus.ValidationFailed;

            return new UpdateTenantQuotaResult(mappedStatus, ValidationErrors: validationErrors);
        }

        var changed = domainStatus == TenantQuotaUpdateStatus.Updated;
        if (changed && !await TenantLifecyclePersistence.TrySaveChangesWithConcurrencyAsync(dbContext, cancellationToken))
        {
            return new UpdateTenantQuotaResult(UpdateTenantQuotaStatus.ConcurrencyConflict);
        }

        var details = await TenantLifecyclePersistence.LoadDetailsAsync(dbContext, tenant, cancellationToken);
        return new UpdateTenantQuotaResult(
            changed ? UpdateTenantQuotaStatus.Updated : UpdateTenantQuotaStatus.NoChange,
            details);
    }
}
