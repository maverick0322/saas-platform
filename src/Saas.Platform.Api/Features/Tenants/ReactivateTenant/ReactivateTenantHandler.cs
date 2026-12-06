using Microsoft.EntityFrameworkCore;
using Saas.Platform.Api.Domain;
using Saas.Platform.Api.Features.Tenants.GetTenantById;
using Saas.Platform.Api.Persistence;

namespace Saas.Platform.Api.Features.Tenants.ReactivateTenant;

public sealed record ReactivateTenantCommand(
    Guid TenantId,
    Guid ExpectedConcurrencyStamp);

public enum ReactivateTenantStatus
{
    Reactivated = 0,
    AlreadyActive = 1,
    NotFound = 2,
    InvalidStateTransition = 3,
    PrerequisiteUnmet = 4,
    ConcurrencyConflict = 5
}

public sealed record ReactivateTenantResult(
    ReactivateTenantStatus Status,
    TenantDetails? Tenant = null,
    string? Reason = null);

public sealed class ReactivateTenantHandler(
    PlatformDbContext dbContext,
    TimeProvider timeProvider)
{
    public async Task<ReactivateTenantResult> HandleAsync(
        ReactivateTenantCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (command.TenantId == Guid.Empty)
        {
            return new ReactivateTenantResult(ReactivateTenantStatus.NotFound);
        }

        var tenant = await TenantLifecyclePersistence.FindTenantForUpdateAsync(dbContext, command.TenantId, cancellationToken);
        if (tenant is null)
        {
            return new ReactivateTenantResult(ReactivateTenantStatus.NotFound);
        }

        if (!TenantLifecyclePersistence.TryBindExpectedStamp(dbContext, tenant, command.ExpectedConcurrencyStamp))
        {
            return new ReactivateTenantResult(ReactivateTenantStatus.ConcurrencyConflict);
        }

        var nowUtc = timeProvider.GetUtcNow();
        var operation = await TenantLifecyclePersistence.FindReadOnlyOperationAsync(dbContext, tenant.Id, cancellationToken);
        if (tenant.OperationalState == TenantOperationalState.Suspendida &&
            operation?.Status == ProvisioningOperationStatus.Completed &&
            !await dbContext.Set<ServiceDatabasePreparationEvidence>().AnyAsync(
                evidence => evidence.OperationId == operation.Id &&
                    evidence.Revision == ServiceDatabasePreparationEvidence.CurrentRevision,
                cancellationToken))
        {
            return new ReactivateTenantResult(
                ReactivateTenantStatus.PrerequisiteUnmet,
                Reason: "The completed provisioning operation must be reconciled to the current service database preparation revision.");
        }

        if (!tenant.TryReactivate(operation, nowUtc, out var domainStatus, out var failureReason))
        {
            var mappedStatus = domainStatus == TenantReactivationStatus.InvalidState
                ? ReactivateTenantStatus.InvalidStateTransition
                : ReactivateTenantStatus.PrerequisiteUnmet;

            return new ReactivateTenantResult(mappedStatus, Reason: failureReason);
        }

        var reactivated = domainStatus == TenantReactivationStatus.Reactivated;
        if (reactivated && !await TenantLifecyclePersistence.TrySaveChangesWithConcurrencyAsync(dbContext, cancellationToken))
        {
            return new ReactivateTenantResult(ReactivateTenantStatus.ConcurrencyConflict);
        }

        var details = TenantDetailsMapper.Map(tenant, operation, nowUtc);
        return new ReactivateTenantResult(
            reactivated ? ReactivateTenantStatus.Reactivated : ReactivateTenantStatus.AlreadyActive,
            details);
    }
}
