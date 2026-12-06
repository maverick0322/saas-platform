using Microsoft.EntityFrameworkCore;
using Npgsql;
using Saas.Platform.Api.Domain;
using Saas.Platform.Api.Persistence;

namespace Saas.Platform.Api.Features.Provisioning;

internal sealed class BackfillServiceDatabasesHandler(
    PlatformDbContext dbContext,
    IProvisioningStageExecutor executor,
    TimeProvider timeProvider)
{
    public async Task<string> HandleAsync(Guid operationId, CancellationToken cancellationToken)
    {
        if (!executor.RequiresCurrentServiceDatabaseEvidence || !executor.SupportsRealProvisioning ||
            !executor.SupportsStage(ProvisioningStage.ServiceDatabases))
        {
            return "SIX_SERVICE_ADAPTER_NOT_CONFIGURED";
        }

        var connectionString = new NpgsqlConnectionStringBuilder(dbContext.Database.GetConnectionString())
        {
            Pooling = false
        };
        await using var connection = new NpgsqlConnection(connectionString.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var acquire = new NpgsqlCommand(
            "SELECT pg_try_advisory_lock(hashtextextended(@lockName, 0))", connection);
        acquire.Parameters.AddWithValue("lockName", $"platform/service-databases/{operationId:D}");
        if (await acquire.ExecuteScalarAsync(cancellationToken) is not true)
        {
            return "BACKFILL_IN_PROGRESS";
        }

        var operation = await dbContext.TenantProvisioningOperations.AsNoTracking()
            .SingleOrDefaultAsync(op => op.Id == operationId, cancellationToken);
        if (operation is null || operation.Status != ProvisioningOperationStatus.Completed ||
            operation.InfrastructureStageState != ProvisioningStageState.Confirmed ||
            operation.ServiceDatabasesStageState != ProvisioningStageState.Confirmed ||
            operation.ClinicalStageState != ProvisioningStageState.Confirmed ||
            operation.IdentityStageState != ProvisioningStageState.Confirmed ||
            !CloudNativePgClusterSpec.TryParseTechnicalReference(operation.InfrastructureResourceRef, out _, out _, out _))
        {
            return "BACKFILL_OPERATION_INELIGIBLE";
        }

        var tenant = await dbContext.Tenants.AsNoTracking()
            .SingleAsync(tenant => tenant.Id == operation.TenantId, cancellationToken);
        if (tenant.OperationalState is not (TenantOperationalState.Activa or TenantOperationalState.Suspendida))
        {
            return "BACKFILL_TENANT_INELIGIBLE";
        }

        if (await dbContext.Set<ServiceDatabasePreparationEvidence>().AnyAsync(
            evidence => evidence.OperationId == operationId && evidence.Revision == ServiceDatabasePreparationEvidence.CurrentRevision,
            cancellationToken))
        {
            return "ALREADY_CONFIRMED";
        }

        executor.ValidateStartupConfiguration();
        var context = new ProvisioningStageContext(
            operation.Id, tenant.Id, tenant.PublicId, tenant.Name, operation.ProvisioningRequestId,
            operation.InitialAdminFullName, operation.InitialAdminEmail, ProvisioningStage.ServiceDatabases,
            RequiresVerification: true, operation.AttemptCount, operation.InfrastructureResourceRef,
            operation.ClinicalMigrationVersion, operation.InitialAdminAccountId);
        var result = await executor.ExecuteStageAsync(context, cancellationToken);
        if (result.Outcome != ProvisioningStageOutcomeKind.StageVerified ||
            result.TechnicalReference != ServiceDatabasePreparationEvidence.CurrentRevision)
        {
            return result.ErrorCode ?? "BACKFILL_UNCONFIRMED";
        }

        // This is a separate record. Extending preparation never rewrites the historical operation.
        await using var confirm = new NpgsqlCommand("""
            INSERT INTO platform.service_database_preparation_evidence (operation_id, revision, confirmed_at_utc)
            SELECT id, @revision, @nowUtc FROM platform.tenant_provisioning_operations
            WHERE id = @operationId AND status = 'COMPLETED' AND infrastructure_resource_ref = @reference
            ON CONFLICT (operation_id, revision) DO NOTHING;
            """, connection);
        confirm.Parameters.AddWithValue("operationId", operationId);
        confirm.Parameters.AddWithValue("revision", ServiceDatabasePreparationEvidence.CurrentRevision);
        confirm.Parameters.AddWithValue("nowUtc", timeProvider.GetUtcNow().ToUniversalTime());
        confirm.Parameters.AddWithValue("reference", operation.InfrastructureResourceRef!);
        return await confirm.ExecuteNonQueryAsync(cancellationToken) == 1 ? "CONFIRMED" : "BACKFILL_UNCONFIRMED";
    }
}
