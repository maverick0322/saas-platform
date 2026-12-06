using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Saas.Platform.Api.Domain;
using Saas.Platform.Api.Features.Provisioning;
using Saas.Platform.Api.Features.Tenants.RegisterTenant;
using Saas.Platform.Api.Persistence;
using Xunit;

namespace Saas.Platform.Tests;

public sealed class ServiceDatabaseEvolutionTests(PostgreSqlFixture fixture) : IClassFixture<PostgreSqlFixture>
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 6, 0, 0, TimeSpan.Zero);
    private const string PreviousMigration = "20261203063458_AddTenantUsesBilling";

    [Fact]
    public async Task Upgrade_LegacyConfirmedOperationCannotActivateBeforeCurrentEvidence()
    {
        var ct = TestContext.Current.CancellationToken;
        var (connection, tenant, operation) = await CreateLegacyAsync(completed: false, ct);
        await using var db = fixture.CreateDbContext(connection);
        var store = new ProvisioningLeaseStore(db);
        var clock = new ManualClock();
        var executor = new ReconciliationExecutor();
        var processor = new ProvisioningOperationProcessor(store, executor, clock,
            new ProvisioningWorkerOptions { Mode = ProvisioningExecutionMode.CloudNativePg, RealActivationEnabled = true },
            NullLogger<ProvisioningOperationProcessor>.Instance);

        var first = await processor.ProcessNextAsync("worker-evolution", ct);
        Assert.Equal(ProvisioningCycleOutcome.DeferredRetry, first.Outcome);
        Assert.Equal(TenantOperationalState.PendienteAdmin, await db.Tenants.Where(t => t.Id == tenant).Select(t => t.OperationalState).SingleAsync(ct));
        Assert.Empty(await db.Set<ServiceDatabasePreparationEvidence>().ToListAsync(ct));
        Assert.Equal(ProvisioningStageState.Confirmed, await db.TenantProvisioningOperations
            .Where(op => op.Id == operation).Select(op => op.ServiceDatabasesStageState).SingleAsync(ct));

        clock.Advance();
        var retry = await processor.ProcessNextAsync("worker-evolution", ct);
        Assert.Equal(ProvisioningCycleOutcome.Completed, retry.Outcome);
        Assert.All(executor.Calls, context => Assert.Equal(operation, context.OperationId));
        Assert.Equal(2, executor.Calls.Count);
        Assert.All(executor.Calls, context =>
        {
            Assert.True(context.RequiresVerification);
            Assert.Equal(ProvisioningStage.ServiceDatabases, context.Stage);
        });
        Assert.Equal(operation, (await db.Set<ServiceDatabasePreparationEvidence>().SingleAsync(ct)).OperationId);
        Assert.Equal(TenantOperationalState.Activa, await db.Tenants.Where(t => t.Id == tenant).Select(t => t.OperationalState).SingleAsync(ct));
        Assert.False(await db.Tenants.Where(t => t.Id == tenant).Select(t => t.UsesBilling).SingleAsync(ct));
    }

    [Fact]
    public async Task Backfill_CompletedOperationKeepsHistoryAndSerializesExplicitRequests()
    {
        var ct = TestContext.Current.CancellationToken;
        var (connection, tenant, operation) = await CreateLegacyAsync(completed: true, ct);
        await using var db = fixture.CreateDbContext(connection);
        await using var competitorDb = fixture.CreateDbContext(connection);
        var before = await db.TenantProvisioningOperations.AsNoTracking().SingleAsync(ct);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executor = new ReconciliationExecutor(async cancellation =>
        {
            entered.SetResult();
            await release.Task.WaitAsync(cancellation);
            return new(ProvisioningStageOutcomeKind.StageVerified, TechnicalReference: ServiceDatabasePreparationEvidence.CurrentRevision);
        });
        var backfill = new BackfillServiceDatabasesHandler(db, executor, new ManualClock());
        var outsider = new BackfillServiceDatabasesHandler(competitorDb, executor, new ManualClock());

        Assert.Equal("BACKFILL_OPERATION_INELIGIBLE", await outsider.HandleAsync(Guid.NewGuid(), ct));
        var running = backfill.HandleAsync(operation, ct);
        try
        {
            await entered.Task.WaitAsync(ct);
            Assert.Equal("BACKFILL_IN_PROGRESS", await outsider.HandleAsync(operation, ct));
        }
        finally
        {
            release.TrySetResult();
        }

        Assert.Equal("CONFIRMED", await running);
        Assert.Equal("ALREADY_CONFIRMED", await outsider.HandleAsync(operation, ct));
        Assert.Single(executor.Calls);

        var after = await db.TenantProvisioningOperations.AsNoTracking().SingleAsync(ct);
        Assert.Equal(before.ConcurrencyStamp, after.ConcurrencyStamp);
        Assert.Equal(before.Status, after.Status);
        Assert.Equal(before.CompletedAtUtc, after.CompletedAtUtc);
        Assert.Equal(before.InfrastructureResourceRef, after.InfrastructureResourceRef);
        Assert.Equal(before.InitialAdminAccountId, after.InitialAdminAccountId);
        Assert.Equal(before.ClinicalEncryptionKeyFingerprint, after.ClinicalEncryptionKeyFingerprint);
        var clinic = await db.Tenants.AsNoTracking().SingleAsync(t => t.Id == tenant, ct);
        Assert.Equal(TenantOperationalState.Activa, clinic.OperationalState);
        Assert.Null(clinic.UsesBilling);
    }

    private async Task<(string Connection, Guid Tenant, Guid Operation)> CreateLegacyAsync(bool completed, CancellationToken ct)
    {
        var connection = await fixture.CreateEmptyDatabaseAsync($"evolution_{Guid.NewGuid():N}", ct);
        await using var db = fixture.CreateDbContext(connection);
        await db.GetService<IMigrator>().MigrateAsync(PreviousMigration, ct);
        var handler = new RegisterTenantHandler(db, new ManualClock(), NullLogger<RegisterTenantHandler>.Instance);
        var registration = await handler.HandleAsync(new RegisterTenantCommand(
            "synthetic-upgrade", "Synthetic", "fixture@synthetic.test", "Synthetic Admin", "admin@synthetic.test", MaxActiveAccounts: 10), ct);
        var tenant = registration.Tenant!;
        var operation = tenant.InitialProvisioning!.OperationId;
        var fingerprint = Enumerable.Repeat((byte)42, 32).ToArray();
        var resource = $"saas-tenant-databases/pg-{tenant.Id:N}@{Guid.NewGuid():D}";
        var admin = Guid.NewGuid().ToString("D");
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE platform.tenant_provisioning_operations
            SET status = {(completed ? "COMPLETED" : "PENDING")}, completed_at_utc = {(completed ? (DateTimeOffset?)Now : null)},
                infrastructure_stage_state = 'CONFIRMED', service_databases_stage_state = 'CONFIRMED',
                clinical_stage_state = 'CONFIRMED', identity_stage_state = 'CONFIRMED', infrastructure_resource_ref = {resource},
                clinical_migration_version = '20261201000000_Synthetic', initial_admin_account_id = {admin},
                clinical_encryption_key_version = 1, clinical_encryption_key_fingerprint = {fingerprint}
            WHERE id = {operation};
            """, ct);
        if (completed)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE platform.tenants SET operational_state = 'ACTIVA', uses_billing = NULL WHERE id = {tenant.Id};
                """, ct);
        }

        await db.Database.MigrateAsync(ct);
        Assert.False(db.Database.HasPendingModelChanges());
        Assert.Empty(await db.Set<ServiceDatabasePreparationEvidence>().ToListAsync(ct));
        return (connection, tenant.Id, operation);
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset current = Now;

        public override DateTimeOffset GetUtcNow() => current;

        public void Advance() => current += TimeSpan.FromMinutes(1);
    }

    private sealed class ReconciliationExecutor(
        Func<CancellationToken, Task<ProvisioningStageResult>>? prepare = null) : IProvisioningStageExecutor
    {
        public bool SupportsRealProvisioning => true;
        public bool RequiresCurrentServiceDatabaseEvidence => true;
        public List<ProvisioningStageContext> Calls { get; } = [];

        public bool SupportsStage(ProvisioningStage stage) => stage == ProvisioningStage.ServiceDatabases;

        public Task<ProvisioningStageResult> ExecuteStageAsync(ProvisioningStageContext context, CancellationToken cancellationToken)
        {
            Calls.Add(context);
            if (prepare is not null)
            {
                return prepare(cancellationToken);
            }

            return Task.FromResult(Calls.Count == 1
                ? new ProvisioningStageResult(ProvisioningStageOutcomeKind.TransientFailure, "DOCUMENTS_UNAVAILABLE")
                : new ProvisioningStageResult(ProvisioningStageOutcomeKind.StageVerified, TechnicalReference: ServiceDatabasePreparationEvidence.CurrentRevision));
        }
    }
}
