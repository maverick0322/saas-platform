using Microsoft.EntityFrameworkCore;
using Saas.Platform.Api.Domain;
using Saas.Platform.Api.Persistence;

namespace Saas.Platform.Api.Features.Tenants.DeletePendingTenant;

public sealed record DeletePendingTenantCommand(
    Guid TenantId,
    Guid ExpectedConcurrencyStamp);

public enum DeletePendingTenantStatus
{
    Deleted = 0,
    NotFound = 1,
    InvalidState = 2,
    ConcurrencyConflict = 3
}

public sealed record DeletePendingTenantResult(
    DeletePendingTenantStatus Status,
    string? ErrorCode = null,
    string? Reason = null);

public sealed class DeletePendingTenantHandler(PlatformDbContext dbContext)
{
    public async Task<DeletePendingTenantResult> HandleAsync(
        DeletePendingTenantCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (command.TenantId == Guid.Empty)
        {
            return new DeletePendingTenantResult(DeletePendingTenantStatus.NotFound);
        }

        var tenant = await TenantLifecyclePersistence.FindTenantForUpdateAsync(
            dbContext,
            command.TenantId,
            cancellationToken);
        if (tenant is null)
        {
            return new DeletePendingTenantResult(DeletePendingTenantStatus.NotFound);
        }

        if (!TenantLifecyclePersistence.TryBindExpectedStamp(dbContext, tenant, command.ExpectedConcurrencyStamp))
        {
            return new DeletePendingTenantResult(DeletePendingTenantStatus.ConcurrencyConflict);
        }

        if (tenant.OperationalState != TenantOperationalState.PendienteAdmin)
        {
            return new DeletePendingTenantResult(
                DeletePendingTenantStatus.InvalidState,
                ErrorCode: "TENANT_NOT_PENDING_ADMIN",
                Reason: $"Tenant in '{tenant.OperationalState.ToCode()}' state cannot be deleted; only PENDIENTE_ADMIN clinics can be deleted.");
        }

        var operations = await dbContext.TenantProvisioningOperations
            .Where(op => op.TenantId == tenant.Id)
            .ToListAsync(cancellationToken);

        if (operations.Count > 0)
        {
            var operationIds = operations.Select(op => op.Id).ToArray();
            var hasEvidence = await dbContext.Set<ServiceDatabasePreparationEvidence>()
                .AnyAsync(evidence => operationIds.Contains(evidence.OperationId), cancellationToken);
            if (hasEvidence)
            {
                return new DeletePendingTenantResult(
                    DeletePendingTenantStatus.InvalidState,
                    ErrorCode: "TENANT_HAS_PROVISIONING_EVIDENCE",
                    Reason: "Clinic already has provisioning evidence and cannot be deleted.");
            }
        }

        await using var transaction = dbContext.Database.IsRelational()
            ? await dbContext.Database.BeginTransactionAsync(cancellationToken)
            : null;

        if (operations.Count > 0)
        {
            dbContext.TenantProvisioningOperations.RemoveRange(operations);
        }

        dbContext.Tenants.Remove(tenant);

        if (!await TenantLifecyclePersistence.TrySaveChangesWithConcurrencyAsync(dbContext, cancellationToken))
        {
            return new DeletePendingTenantResult(DeletePendingTenantStatus.ConcurrencyConflict);
        }

        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }

        return new DeletePendingTenantResult(DeletePendingTenantStatus.Deleted);
    }
}
