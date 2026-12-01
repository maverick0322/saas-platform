using Saas.Platform.Api.Domain;
using Saas.Platform.Api.Features.Tenants.GetTenantById;
using Saas.Platform.Api.Persistence;

namespace Saas.Platform.Api.Features.Tenants.SuspendTenant;

public sealed record SuspendTenantCommand(
    Guid TenantId,
    Guid ExpectedConcurrencyStamp);

public enum SuspendTenantStatus
{
    Suspended = 0,
    AlreadySuspended = 1,
    NotFound = 2,
    InvalidStateTransition = 3,
    ConcurrencyConflict = 4
}

public sealed record SuspendTenantResult(
    SuspendTenantStatus Status,
    TenantDetails? Tenant = null,
    string? Reason = null);

public sealed class SuspendTenantHandler(
    PlatformDbContext dbContext,
    TimeProvider timeProvider)
{
    public async Task<SuspendTenantResult> HandleAsync(
        SuspendTenantCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (command.TenantId == Guid.Empty)
        {
            return new SuspendTenantResult(SuspendTenantStatus.NotFound);
        }

        var tenant = await TenantLifecyclePersistence.FindTenantForUpdateAsync(dbContext, command.TenantId, cancellationToken);
        if (tenant is null)
        {
            return new SuspendTenantResult(SuspendTenantStatus.NotFound);
        }

        if (!TenantLifecyclePersistence.TryBindExpectedStamp(dbContext, tenant, command.ExpectedConcurrencyStamp))
        {
            return new SuspendTenantResult(SuspendTenantStatus.ConcurrencyConflict);
        }

        var nowUtc = timeProvider.GetUtcNow();
        if (!tenant.TrySuspend(nowUtc, out var domainStatus))
        {
            return new SuspendTenantResult(
                SuspendTenantStatus.InvalidStateTransition,
                Reason: $"Tenant in '{tenant.OperationalState.ToCode()}' state cannot be suspended; only ACTIVA clinics can be suspended.");
        }

        var transitioned = domainStatus == TenantStateTransitionStatus.Transitioned;
        if (transitioned && !await TenantLifecyclePersistence.TrySaveChangesWithConcurrencyAsync(dbContext, cancellationToken))
        {
            return new SuspendTenantResult(SuspendTenantStatus.ConcurrencyConflict);
        }

        var details = await TenantLifecyclePersistence.LoadDetailsAsync(dbContext, tenant, nowUtc, cancellationToken);
        return new SuspendTenantResult(
            transitioned ? SuspendTenantStatus.Suspended : SuspendTenantStatus.AlreadySuspended,
            details);
    }
}
