using System.Net;
using System.Net.Sockets;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Saas.Contracts.PlatformIdentity.V1;
using Saas.Platform.Api;
using Saas.Platform.Api.Domain;
using Saas.Platform.Api.Features.Provisioning;
using Saas.Platform.Api.Features.Tenants.GetTenantAccessState;
using Saas.Platform.Api.Features.Tenants.GetTenantById;
using Saas.Platform.Api.Features.Tenants.RegisterTenant;
using Xunit;
using DomainOperationalState = Saas.Platform.Api.Domain.TenantOperationalState;
using ProtoOperationalState = Saas.Contracts.PlatformIdentity.V1.TenantOperationalState;

namespace Saas.Platform.Tests;

public sealed class Plat05dTenantActivationIntegrationTests(PostgreSqlFixture fixture)
    : IClassFixture<PostgreSqlFixture>
{
    private static readonly string SyntheticTestServiceKey = InternalGrpcTestPkiBundle.GenerateCredential();

    private static readonly Method<GetTenantAccessStateRequest, GetTenantAccessStateResponse> GetTenantAccessStateMethod =
        new(
            MethodType.Unary,
            "vital.platform_identity.v1.TenantAccessService",
            "GetTenantAccessState",
            Marshallers.Create(
                static r => Google.Protobuf.MessageExtensions.ToByteArray(r),
                static bytes => GetTenantAccessStateRequest.Parser.ParseFrom(bytes)),
            Marshallers.Create(
                static r => Google.Protobuf.MessageExtensions.ToByteArray(r),
                static bytes => GetTenantAccessStateResponse.Parser.ParseFrom(bytes)));

    [Fact]
    public async Task AtomicActivation_UpdatesTenantAndOperationConsistently_AndUpdatesAccessAndDetailReads()
    {
        var ct = TestContext.Current.CancellationToken;
        var dbConnectionString = await CreateMigratedDbAsync("atomic_ok", ct);
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 11, 29, 10, 0, 0, TimeSpan.Zero));
        var (tenantId, opId) = await RegisterTenantAsync(dbConnectionString, "clinica-plat05d-01", clock, ct);

        await using var db = fixture.CreateDbContext(dbConnectionString);
        var leaseStore = new ProvisioningLeaseStore(db);

        // Antes de activar: PENDIENTE_ADMIN y MayAuthenticate = false en handlers y gRPC.
        var accessBefore = await new GetTenantAccessStateHandler(db, clock)
            .HandleAsync(GetTenantAccessStateQuery.ByTenantId(tenantId), ct);
        Assert.Equal(GetTenantAccessStateStatus.Found, accessBefore.Status);
        Assert.NotNull(accessBefore.Tenant);
        Assert.Equal(DomainOperationalState.PendienteAdmin, accessBefore.Tenant.State);
        Assert.False(accessBefore.Tenant.MayAuthenticate);

        var detailBefore = await new GetTenantByIdHandler(db, clock)
            .HandleAsync(new GetTenantByIdQuery(tenantId), ct);
        Assert.NotNull(detailBefore);
        Assert.Equal(DomainOperationalState.PendienteAdmin, detailBefore.OperationalState);
        Assert.Equal(TenantOperationalStateExtensions.PendienteAdminCode, detailBefore.OperationalStateCode);
        Assert.False(detailBefore.MayAuthenticate);

        await using var grpcHost = await StartGrpcApiHostAsync(dbConnectionString, clock, ct);
        var grpcBefore = await grpcHost.CallAsync(
            new GetTenantAccessStateRequest { TenantId = tenantId.ToString("D") },
            SyntheticTestServiceKey,
            ct);
        Assert.Equal(ProtoOperationalState.PendienteAdmin, grpcBefore.State);
        Assert.False(grpcBefore.MayAuthenticate);

        // Ejecutar ciclo completo con adaptador real simulado y RealActivationEnabled = true.
        var (initialTenantStamp, initialOpStamp) = await ReadConcurrencyStampsAsync(dbConnectionString, tenantId, opId, ct);
        clock.Advance(TimeSpan.FromMinutes(1));
        var adminId = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";
        var stageExecutor = new FakeRealProvisioningExecutor(adminId);
        var processor = CreateProcessor(leaseStore, stageExecutor, clock, realActivationEnabled: true);

        var cycle = await processor.ProcessNextAsync("worker-plat05d-01", ct);
        Assert.Equal(ProvisioningCycleOutcome.Completed, cycle.Outcome);
        Assert.Equal(opId, cycle.OperationId);

        // Validar consistencia durable de Tenant + Operación.
        await using (var verifyConn = new NpgsqlConnection(dbConnectionString))
        {
            await verifyConn.OpenAsync(ct);
            await using var cmd = new NpgsqlCommand(
                """
                SELECT t.operational_state,
                       t.updated_at_utc,
                       t.concurrency_stamp,
                       op.status,
                       op.completed_at_utc,
                       op.updated_at_utc,
                       op.concurrency_stamp,
                       op.lease_owner,
                       op.lease_until_utc,
                       op.next_attempt_at_utc,
                       op.last_error_code,
                       op.last_error_summary,
                       op.manual_intervention_required
                FROM platform.tenants AS t
                INNER JOIN platform.tenant_provisioning_operations AS op ON op.tenant_id = t.id
                WHERE t.id = @tenantId AND op.id = @opId;
                """,
                verifyConn);
            cmd.Parameters.AddWithValue("tenantId", tenantId);
            cmd.Parameters.AddWithValue("opId", opId);

            await using var reader = await cmd.ExecuteReaderAsync(ct);
            Assert.True(await reader.ReadAsync(ct));

            Assert.Equal(TenantOperationalStateExtensions.ActivaCode, reader.GetString(0));
            Assert.Equal(clock.GetUtcNow(), reader.GetFieldValue<DateTimeOffset>(1));
            Assert.NotEqual(initialTenantStamp, reader.GetGuid(2));
            Assert.Equal(ProvisioningOperationStatusExtensions.CompletedCode, reader.GetString(3));
            Assert.Equal(clock.GetUtcNow(), reader.GetFieldValue<DateTimeOffset>(4));
            Assert.Equal(clock.GetUtcNow(), reader.GetFieldValue<DateTimeOffset>(5));
            Assert.NotEqual(initialOpStamp, reader.GetGuid(6));
            Assert.True(reader.IsDBNull(7)); // lease_owner
            Assert.True(reader.IsDBNull(8)); // lease_until_utc
            Assert.True(reader.IsDBNull(9)); // next_attempt_at_utc
            Assert.True(reader.IsDBNull(10)); // last_error_code
            Assert.True(reader.IsDBNull(11)); // last_error_summary
            Assert.False(reader.GetBoolean(12)); // manual_intervention_required
        }

        // Después de activar técnicamente sin plan comercial asignado: ACTIVA pero MayAuthenticate = false (política PLAT-07).
        var accessAfter = await new GetTenantAccessStateHandler(db, clock)
            .HandleAsync(GetTenantAccessStateQuery.ByTenantId(tenantId), ct);
        Assert.Equal(GetTenantAccessStateStatus.Found, accessAfter.Status);
        Assert.NotNull(accessAfter.Tenant);
        Assert.Equal(DomainOperationalState.Activa, accessAfter.Tenant.State);
        Assert.False(accessAfter.Tenant.MayAuthenticate);

        var detailAfter = await new GetTenantByIdHandler(db, clock)
            .HandleAsync(new GetTenantByIdQuery(tenantId), ct);
        Assert.NotNull(detailAfter);
        Assert.Equal(DomainOperationalState.Activa, detailAfter.OperationalState);
        Assert.Equal(TenantOperationalStateExtensions.ActivaCode, detailAfter.OperationalStateCode);
        Assert.False(detailAfter.MayAuthenticate);
        Assert.NotNull(detailAfter.InitialProvisioning);
        Assert.Equal(ProvisioningOperationStatus.Completed, detailAfter.InitialProvisioning.Status);
        Assert.Equal(ProvisioningOperationStatusExtensions.CompletedCode, detailAfter.InitialProvisioning.StatusCode);
        Assert.Equal(clock.GetUtcNow(), detailAfter.InitialProvisioning.CompletedAtUtc);

        var grpcAfter = await grpcHost.CallAsync(
            new GetTenantAccessStateRequest { Slug = "clinica-plat05d-01" },
            SyntheticTestServiceKey,
            ct);
        Assert.Equal(ProtoOperationalState.Activa, grpcAfter.State);
        Assert.False(grpcAfter.MayAuthenticate);
    }

    [Fact]
    public async Task AtomicActivation_WhenFailureOccursBeforeCommit_RollsBackBothTenantAndOperation()
    {
        var ct = TestContext.Current.CancellationToken;
        var dbConnectionString = await CreateMigratedDbAsync("rollback", ct);
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 11, 29, 10, 30, 0, TimeSpan.Zero));
        var (tenantId, opId) = await RegisterTenantAsync(dbConnectionString, "clinica-rollback", clock, ct);

        await using var db = fixture.CreateDbContext(dbConnectionString);
        var leaseStore = new ProvisioningLeaseStore(db);

        var acquired = await leaseStore.TryAcquireNextAsync("worker-rollback", clock.GetUtcNow(), TimeSpan.FromMinutes(2), 4, ct);
        Assert.NotNull(acquired);
        await ConfirmAllStagesAndCryptoEvidenceAsync(leaseStore, acquired.Token, clock.GetUtcNow(), "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb", ct);

        clock.Advance(TimeSpan.FromSeconds(10));
        var result = await leaseStore.TryCompleteAndActivateTenantAsync(
            acquired.Token,
            tenantId,
            clock,
            realProvisioningAdaptersUsed: true,
            realActivationEnabled: true,
            ct,
            beforeCommitHook: _ => throw new IOException("Simulated pre-commit transport drop."));

        Assert.Equal(TenantActivationStatus.TransientFailure, result.Status);

        var state = await ReadStateSnapshotAsync(dbConnectionString, tenantId, opId, ct);
        Assert.Equal(TenantOperationalStateExtensions.PendienteAdminCode, state.OperationalState);
        Assert.Equal(ProvisioningOperationStatusExtensions.InProgressCode, state.OperationStatus);
        Assert.Null(state.CompletedAtUtc);
        Assert.Equal("worker-rollback", state.LeaseOwner);

        var access = await new GetTenantAccessStateHandler(db, clock)
            .HandleAsync(GetTenantAccessStateQuery.ByTenantId(tenantId), ct);
        Assert.NotNull(access.Tenant);
        Assert.False(access.Tenant.MayAuthenticate);
    }

    [Fact]
    public async Task AtomicActivation_WhenUnexpectedProgrammingExceptionOccursBeforeCommit_RollsBackAndPropagates()
    {
        var ct = TestContext.Current.CancellationToken;
        var dbConnectionString = await CreateMigratedDbAsync("unexpected_ex", ct);
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 11, 29, 10, 40, 0, TimeSpan.Zero));
        var (tenantId, opId) = await RegisterTenantAsync(dbConnectionString, "clinica-unexp", clock, ct);

        await using var db = fixture.CreateDbContext(dbConnectionString);
        var leaseStore = new ProvisioningLeaseStore(db);

        var acquired = await leaseStore.TryAcquireNextAsync("worker-unexp", clock.GetUtcNow(), TimeSpan.FromMinutes(2), 4, ct);
        Assert.NotNull(acquired);
        await ConfirmAllStagesAndCryptoEvidenceAsync(leaseStore, acquired.Token, clock.GetUtcNow(), "12121212-aaaa-4aaa-8aaa-121212121212", ct);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            leaseStore.TryCompleteAndActivateTenantAsync(
                acquired.Token,
                tenantId,
                clock,
                realProvisioningAdaptersUsed: true,
                realActivationEnabled: true,
                ct,
                beforeCommitHook: _ => throw new InvalidOperationException("Simulated unexpected bug before commit.")));

        var state = await ReadStateSnapshotAsync(dbConnectionString, tenantId, opId, ct);
        Assert.Equal(TenantOperationalStateExtensions.PendienteAdminCode, state.OperationalState);
        Assert.Equal(ProvisioningOperationStatusExtensions.InProgressCode, state.OperationStatus);
        Assert.Null(state.CompletedAtUtc);
        Assert.Equal("worker-unexp", state.LeaseOwner);
    }

    [Fact]
    public async Task AtomicActivation_WhenLeaseExpiresWhileWaitingOnRowLock_RejectsActivationAndPreservesBothEntities()
    {
        var ct = TestContext.Current.CancellationToken;
        var dbConnectionString = await CreateMigratedDbAsync("lock_expire", ct);
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 11, 29, 10, 50, 0, TimeSpan.Zero));
        var (tenantId, opId) = await RegisterTenantAsync(dbConnectionString, "clinica-lock-wait", clock, ct);

        await using var db = fixture.CreateDbContext(dbConnectionString);
        var leaseStore = new ProvisioningLeaseStore(db);

        var acquired = await leaseStore.TryAcquireNextAsync("worker-lock-wait", clock.GetUtcNow(), TimeSpan.FromSeconds(60), 4, ct);
        Assert.NotNull(acquired);
        await ConfirmAllStagesAndCryptoEvidenceAsync(leaseStore, acquired.Token, clock.GetUtcNow(), "13131313-bbbb-4bbb-8bbb-131313131313", ct);

        // Segunda conexión PostgreSQL real mantiene bloqueo exclusivo sobre la fila mientras avanza el tiempo del lease.
        await using var holderConn = new NpgsqlConnection(dbConnectionString);
        await holderConn.OpenAsync(ct);
        await using var holderTx = await holderConn.BeginTransactionAsync(ct);
        await using (var lockCmd = new NpgsqlCommand(
            "SELECT id FROM platform.tenant_provisioning_operations WHERE id = @opId FOR UPDATE;",
            holderConn,
            holderTx))
        {
            lockCmd.Parameters.AddWithValue("opId", opId);
            Assert.NotNull(await lockCmd.ExecuteScalarAsync(ct));
        }

        var activationTask = Task.Run(
            () => leaseStore.TryCompleteAndActivateTenantAsync(
                acquired.Token,
                tenantId,
                clock,
                realProvisioningAdaptersUsed: true,
                realActivationEnabled: true,
                ct),
            ct);

        // Esperar brevemente a que TryCompleteAndActivateTenantAsync quede bloqueado esperando el lock en PostgreSQL.
        await Task.Delay(250, ct);
        Assert.False(activationTask.IsCompleted);

        // El lease expira mientras esperaba el lock; luego la otra conexión libera el lock.
        clock.Advance(TimeSpan.FromSeconds(75));
        await holderTx.CommitAsync(ct);

        var activationResult = await activationTask;
        Assert.Equal(TenantActivationStatus.LeaseLost, activationResult.Status);

        var state = await ReadStateSnapshotAsync(dbConnectionString, tenantId, opId, ct);
        Assert.Equal(TenantOperationalStateExtensions.PendienteAdminCode, state.OperationalState);
        Assert.Equal(ProvisioningOperationStatusExtensions.InProgressCode, state.OperationStatus);
        Assert.Null(state.CompletedAtUtc);
        Assert.Equal("worker-lock-wait", state.LeaseOwner);
    }

    [Fact]
    public async Task AtomicActivation_EnforcesLeaseFencing_AgainstExpiredAndStaleWorkers()
    {
        var ct = TestContext.Current.CancellationToken;
        var dbConnectionString = await CreateMigratedDbAsync("fencing", ct);
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 11, 29, 11, 0, 0, TimeSpan.Zero));
        var (tenantId, opId) = await RegisterTenantAsync(dbConnectionString, "clinica-fence", clock, ct);

        await using var dbA = fixture.CreateDbContext(dbConnectionString);
        await using var dbB = fixture.CreateDbContext(dbConnectionString);
        var storeA = new ProvisioningLeaseStore(dbA);
        var storeB = new ProvisioningLeaseStore(dbB);

        var leaseA = await storeA.TryAcquireNextAsync("worker-a", clock.GetUtcNow(), TimeSpan.FromSeconds(30), 4, ct);
        Assert.NotNull(leaseA);
        await ConfirmAllStagesAndCryptoEvidenceAsync(storeA, leaseA.Token, clock.GetUtcNow(), "cccccccc-cccc-4ccc-8ccc-cccccccccccc", ct);

        // Lease de A expirado sin robo todavía -> rechazado por fence.
        clock.Advance(TimeSpan.FromSeconds(45));
        var expiredAttempt = await storeA.TryCompleteAndActivateTenantAsync(
            leaseA.Token,
            tenantId,
            clock,
            realProvisioningAdaptersUsed: true,
            realActivationEnabled: true,
            ct);
        Assert.Equal(TenantActivationStatus.LeaseLost, expiredAttempt.Status);

        // Worker B adquiere nuevo lease (leaseVersion = 2); token obsoleto de A también falla aunque lease siga vigente.
        var leaseB = await storeB.TryAcquireNextAsync("worker-b", clock.GetUtcNow(), TimeSpan.FromSeconds(60), 4, ct);
        Assert.NotNull(leaseB);
        Assert.True(leaseB.Token.LeaseVersion > leaseA.Token.LeaseVersion);

        var staleAttempt = await storeA.TryCompleteAndActivateTenantAsync(
            leaseA.Token,
            tenantId,
            clock,
            realProvisioningAdaptersUsed: true,
            realActivationEnabled: true,
            ct);
        Assert.Equal(TenantActivationStatus.LeaseLost, staleAttempt.Status);

        var beforeCommitSnapshot = await ReadStateSnapshotAsync(dbConnectionString, tenantId, opId, ct);
        Assert.Equal(TenantOperationalStateExtensions.PendienteAdminCode, beforeCommitSnapshot.OperationalState);

        // Worker B vigente logra activar atómicamente.
        var validAttempt = await storeB.TryCompleteAndActivateTenantAsync(
            leaseB.Token,
            tenantId,
            clock,
            realProvisioningAdaptersUsed: true,
            realActivationEnabled: true,
            ct);
        Assert.Equal(TenantActivationStatus.Activated, validAttempt.Status);
    }

    [Fact]
    public async Task AtomicActivation_WhenAlreadyCompletedCoherently_IsIdempotentAndPreservesCompletedAtUtc()
    {
        var ct = TestContext.Current.CancellationToken;
        var dbConnectionString = await CreateMigratedDbAsync("idempotent", ct);
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 11, 29, 11, 30, 0, TimeSpan.Zero));
        var (tenantId, opId) = await RegisterTenantAsync(dbConnectionString, "clinica-idem", clock, ct);

        await using var db = fixture.CreateDbContext(dbConnectionString);
        var leaseStore = new ProvisioningLeaseStore(db);

        var acquired = await leaseStore.TryAcquireNextAsync("worker-idem", clock.GetUtcNow(), TimeSpan.FromMinutes(2), 4, ct);
        Assert.NotNull(acquired);
        await ConfirmAllStagesAndCryptoEvidenceAsync(leaseStore, acquired.Token, clock.GetUtcNow(), "dddddddd-dddd-4ddd-8ddd-dddddddddddd", ct);

        clock.Advance(TimeSpan.FromSeconds(15));
        var firstActivatedAt = clock.GetUtcNow();
        var first = await leaseStore.TryCompleteAndActivateTenantAsync(
            acquired.Token,
            tenantId,
            clock,
            realProvisioningAdaptersUsed: true,
            realActivationEnabled: true,
            ct);
        Assert.Equal(TenantActivationStatus.Activated, first.Status);
        Assert.Equal(firstActivatedAt, first.CompletedAtUtc);

        var stampsAfterFirst = await ReadConcurrencyStampsAsync(dbConnectionString, tenantId, opId, ct);

        // Reintento tardío sobre la pareja coherente COMPLETED + ACTIVA.
        clock.Advance(TimeSpan.FromMinutes(10));
        var replay = await leaseStore.TryCompleteAndActivateTenantAsync(
            acquired.Token,
            tenantId,
            clock,
            realProvisioningAdaptersUsed: true,
            realActivationEnabled: true,
            ct);
        Assert.Equal(TenantActivationStatus.AlreadyCompleted, replay.Status);
        Assert.Equal(firstActivatedAt, replay.CompletedAtUtc);

        var stampsAfterReplay = await ReadConcurrencyStampsAsync(dbConnectionString, tenantId, opId, ct);
        Assert.Equal(stampsAfterFirst, stampsAfterReplay);
    }

    [Fact]
    public async Task UncertainCommit_WhenCommitPersistedBeforeResponseLoss_ReturnsAlreadyCompletedPreservingCompletedAtUtc()
    {
        var ct = TestContext.Current.CancellationToken;
        var dbConnectionString = await CreateMigratedDbAsync("uncertain_persisted", ct);
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero));
        var (tenantId, opId) = await RegisterTenantAsync(dbConnectionString, "clinica-unc-persisted", clock, ct);

        await using var db = fixture.CreateDbContext(dbConnectionString);
        var leaseStore = new ProvisioningLeaseStore(db);

        var acquired = await leaseStore.TryAcquireNextAsync("worker-unc-persisted", clock.GetUtcNow(), TimeSpan.FromMinutes(2), 4, ct);
        Assert.NotNull(acquired);
        await ConfirmAllStagesAndCryptoEvidenceAsync(leaseStore, acquired.Token, clock.GetUtcNow(), "eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeee", ct);

        clock.Advance(TimeSpan.FromSeconds(5));
        var persistedAt = clock.GetUtcNow();

        // PostgreSQL real realiza COMMIT y luego se inyecta fallo de transporte simulando pérdida del ACK.
        var outcome = await leaseStore.TryCompleteAndActivateTenantAsync(
            acquired.Token,
            tenantId,
            clock,
            realProvisioningAdaptersUsed: true,
            realActivationEnabled: true,
            ct,
            beforeCommitHook: null,
            commitOverride: async (tx, token) =>
            {
                await tx.CommitAsync(token);
                throw new IOException("Injected network drop reading commit ACK.");
            });

        Assert.Equal(TenantActivationStatus.AlreadyCompleted, outcome.Status);
        Assert.Equal(persistedAt, outcome.CompletedAtUtc);

        var snap = await ReadStateSnapshotAsync(dbConnectionString, tenantId, opId, ct);
        Assert.Equal(TenantOperationalStateExtensions.ActivaCode, snap.OperationalState);
        Assert.Equal(ProvisioningOperationStatusExtensions.CompletedCode, snap.OperationStatus);
        Assert.Equal(persistedAt, snap.CompletedAtUtc);
    }

    [Fact]
    public async Task UncertainCommit_WhenRollbackConfirmedOnFreshConnection_ReturnsTransientFailureAndCompletesWithoutRerunningStages()
    {
        var ct = TestContext.Current.CancellationToken;
        var dbConnectionString = await CreateMigratedDbAsync("uncertain_rollback", ct);
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 11, 29, 12, 15, 0, TimeSpan.Zero));
        var (tenantId, opId) = await RegisterTenantAsync(dbConnectionString, "clinica-unc-rb", clock, ct);

        await using var db = fixture.CreateDbContext(dbConnectionString);
        var leaseStore = new ProvisioningLeaseStore(db);

        var acquired = await leaseStore.TryAcquireNextAsync("worker-unc-rb", clock.GetUtcNow(), TimeSpan.FromMinutes(2), 4, ct);
        Assert.NotNull(acquired);
        await ConfirmAllStagesAndCryptoEvidenceAsync(leaseStore, acquired.Token, clock.GetUtcNow(), "ffffffff-ffff-4fff-8fff-ffffffffffff", ct);

        clock.Advance(TimeSpan.FromSeconds(10));
        // PostgreSQL real hace rollback seguido de TimeoutException inyectado en transporte.
        var outcome = await leaseStore.TryCompleteAndActivateTenantAsync(
            acquired.Token,
            tenantId,
            clock,
            realProvisioningAdaptersUsed: true,
            realActivationEnabled: true,
            ct,
            beforeCommitHook: null,
            commitOverride: async (tx, token) =>
            {
                await tx.RollbackAsync(token);
                throw new TimeoutException("Injected timeout waiting on commit response.");
            });

        Assert.Equal(TenantActivationStatus.TransientFailure, outcome.Status);
        Assert.Equal("ACTIVATION_COMMIT_NOT_PERSISTED", outcome.ErrorCode);

        Assert.True(await leaseStore.TryReleaseWithRecoverableFailureAsync(
            acquired.Token,
            markStageVerificationRequired: null,
            errorCode: outcome.ErrorCode!,
            errorSummary: outcome.ErrorSummary!,
            utcNow: clock.GetUtcNow().AddSeconds(1),
            nextAttemptAtUtc: clock.GetUtcNow().AddSeconds(10),
            manualInterventionRequired: false,
            ct));

        clock.Advance(TimeSpan.FromSeconds(15));
        var noOpExecutor = new AssertZeroStagesExecutor();
        var processor = CreateProcessor(leaseStore, noOpExecutor, clock, realActivationEnabled: true);
        var finalCycle = await processor.ProcessNextAsync("worker-unc-retry", ct);

        Assert.Equal(ProvisioningCycleOutcome.Completed, finalCycle.Outcome);
        Assert.Equal(0, noOpExecutor.InvocationCount);
        var snap = await ReadStateSnapshotAsync(dbConnectionString, tenantId, opId, ct);
        Assert.Equal(TenantOperationalStateExtensions.ActivaCode, snap.OperationalState);
        Assert.Equal(ProvisioningOperationStatusExtensions.CompletedCode, snap.OperationStatus);
    }

    [Fact]
    public async Task UncertainCommit_WhenOriginalTransactionStillHoldsLock_ReturnsUncertainCommitWithoutDeclaringRollback()
    {
        var ct = TestContext.Current.CancellationToken;
        var dbConnectionString = await CreateMigratedDbAsync("uncertain_inflight", ct);
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 11, 29, 12, 30, 0, TimeSpan.Zero));
        var (tenantId, opId) = await RegisterTenantAsync(dbConnectionString, "clinica-unc-inflight", clock, ct);

        await using var db = fixture.CreateDbContext(dbConnectionString);
        var leaseStore = new ProvisioningLeaseStore(db);

        var acquired = await leaseStore.TryAcquireNextAsync("worker-inflight", clock.GetUtcNow(), TimeSpan.FromMinutes(2), 4, ct);
        Assert.NotNull(acquired);
        await ConfirmAllStagesAndCryptoEvidenceAsync(leaseStore, acquired.Token, clock.GetUtcNow(), "14141414-cccc-4ccc-8ccc-141414141414", ct);

        // Transacción real en curso que ya actualizó tenant + operación y retiene el lock sin confirmar aún.
        var committedAt = clock.GetUtcNow().AddSeconds(5);
        await using var inFlightConn = new NpgsqlConnection(dbConnectionString);
        await inFlightConn.OpenAsync(ct);
        await using var inFlightTx = await inFlightConn.BeginTransactionAsync(ct);

        await using (var updateCmd = new NpgsqlCommand(
            """
            UPDATE platform.tenants
            SET operational_state = 'ACTIVA', updated_at_utc = @utcNow, concurrency_stamp = @stamp1
            WHERE id = @tenantId;

            UPDATE platform.tenant_provisioning_operations
            SET status = 'COMPLETED',
                completed_at_utc = @utcNow,
                updated_at_utc = @utcNow,
                lease_owner = NULL,
                lease_until_utc = NULL,
                next_attempt_at_utc = NULL,
                manual_intervention_required = FALSE,
                last_error_code = NULL,
                last_error_summary = NULL,
                concurrency_stamp = @stamp2
            WHERE id = @opId;
            """,
            inFlightConn,
            inFlightTx))
        {
            updateCmd.Parameters.AddWithValue("tenantId", tenantId);
            updateCmd.Parameters.AddWithValue("opId", opId);
            updateCmd.Parameters.AddWithValue("utcNow", committedAt);
            updateCmd.Parameters.AddWithValue("stamp1", Guid.NewGuid());
            updateCmd.Parameters.AddWithValue("stamp2", Guid.NewGuid());
            Assert.Equal(2, await updateCmd.ExecuteNonQueryAsync(ct));
        }

        // Con lock_timeout acotado (150ms) mientras la transacción sigue viva: NO puede declarar rollback concluyente.
        var whileInFlight = await leaseStore.InspectActivationOutcomeAfterUncertainCommitAsync(
            opId,
            tenantId,
            TimeSpan.FromMilliseconds(150),
            connectionStringOverride: null,
            ct);

        Assert.Equal(TenantActivationStatus.UncertainCommit, whileInFlight.Status);
        Assert.NotEqual("ACTIVATION_COMMIT_NOT_PERSISTED", whileInFlight.ErrorCode);

        // Una vez confirma la transacción original, la conciliación reconoce AlreadyCompleted sin mutar completed_at_utc.
        await inFlightTx.CommitAsync(ct);

        var afterCommit = await leaseStore.InspectActivationOutcomeAfterUncertainCommitAsync(
            opId,
            tenantId,
            TimeSpan.FromMilliseconds(150),
            connectionStringOverride: null,
            ct);

        Assert.Equal(TenantActivationStatus.AlreadyCompleted, afterCommit.Status);
        Assert.Equal(committedAt, afterCommit.CompletedAtUtc);
    }

    [Fact]
    public async Task UncertainCommit_WhenFreshReconciliationCannotConnect_ReturnsUncertainCommitAndPreservesConfirmedStages()
    {
        var ct = TestContext.Current.CancellationToken;
        var dbConnectionString = await CreateMigratedDbAsync("uncertain_unreach", ct);
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 11, 29, 12, 45, 0, TimeSpan.Zero));
        var (tenantId, opId) = await RegisterTenantAsync(dbConnectionString, "clinica-unc-unreach", clock, ct);

        await using var db = fixture.CreateDbContext(dbConnectionString);
        var leaseStore = new ProvisioningLeaseStore(db);

        var acquired = await leaseStore.TryAcquireNextAsync("worker-unc-unreach", clock.GetUtcNow(), TimeSpan.FromMinutes(2), 4, ct);
        Assert.NotNull(acquired);
        await ConfirmAllStagesAndCryptoEvidenceAsync(leaseStore, acquired.Token, clock.GetUtcNow(), "15151515-dddd-4ddd-8ddd-151515151515", ct);

        // Fallo de transporte en commit + fallo inyectado al abrir la conexión nueva de conciliación.
        var brokenReconcileConn = "Host=127.0.0.1;Port=1;Database=unreachable;Username=u;Password=p;Timeout=1";
        var outcome = await leaseStore.TryCompleteAndActivateTenantAsync(
            acquired.Token,
            tenantId,
            clock,
            realProvisioningAdaptersUsed: true,
            realActivationEnabled: true,
            ct,
            beforeCommitHook: null,
            commitOverride: async (tx, token) =>
            {
                await tx.RollbackAsync(token);
                throw new IOException("Injected socket reset during commit.");
            },
            reconciliationConnectionStringOverride: brokenReconcileConn);

        Assert.Equal(TenantActivationStatus.UncertainCommit, outcome.Status);
        Assert.Equal("ACTIVATION_UNCERTAIN_COMMIT", outcome.ErrorCode);

        // Al liberar con el resultado incierto, todas las etapas permanecen CONFIRMED y el reintento concluye sin duplicarlas.
        Assert.True(await leaseStore.TryReleaseWithRecoverableFailureAsync(
            acquired.Token,
            markStageVerificationRequired: null,
            errorCode: outcome.ErrorCode!,
            errorSummary: outcome.ErrorSummary!,
            utcNow: clock.GetUtcNow().AddSeconds(1),
            nextAttemptAtUtc: clock.GetUtcNow().AddSeconds(10),
            manualInterventionRequired: false,
            ct));

        var loadedOp = await db.TenantProvisioningOperations.AsNoTracking().SingleAsync(o => o.Id == opId, ct);
        Assert.Equal(ProvisioningStageState.Confirmed, loadedOp.InfrastructureStageState);
        Assert.Equal(ProvisioningStageState.Confirmed, loadedOp.ServiceDatabasesStageState);
        Assert.Equal(ProvisioningStageState.Confirmed, loadedOp.ClinicalStageState);
        Assert.Equal(ProvisioningStageState.Confirmed, loadedOp.IdentityStageState);

        clock.Advance(TimeSpan.FromSeconds(15));
        var noOpExecutor = new AssertZeroStagesExecutor();
        var processor = CreateProcessor(leaseStore, noOpExecutor, clock, realActivationEnabled: true);
        var recoveryCycle = await processor.ProcessNextAsync("worker-recover-unreach", ct);

        Assert.Equal(ProvisioningCycleOutcome.Completed, recoveryCycle.Outcome);
        Assert.Equal(0, noOpExecutor.InvocationCount);
    }

    [Fact]
    public async Task UncertainCommit_WhenCancelledDuringCommit_ReconcilesPersistedCommitWithoutAssumingRollback()
    {
        var ct = TestContext.Current.CancellationToken;
        var dbConnectionString = await CreateMigratedDbAsync("uncertain_cancel", ct);
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 11, 29, 12, 55, 0, TimeSpan.Zero));
        var (tenantId, opId) = await RegisterTenantAsync(dbConnectionString, "clinica-unc-cancel", clock, ct);

        await using var db = fixture.CreateDbContext(dbConnectionString);
        var leaseStore = new ProvisioningLeaseStore(db);

        var acquired = await leaseStore.TryAcquireNextAsync("worker-unc-cancel", clock.GetUtcNow(), TimeSpan.FromMinutes(2), 4, ct);
        Assert.NotNull(acquired);
        await ConfirmAllStagesAndCryptoEvidenceAsync(leaseStore, acquired.Token, clock.GetUtcNow(), "16161616-eeee-4eee-8eee-161616161616", ct);

        using var commitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        clock.Advance(TimeSpan.FromSeconds(5));
        var persistedAt = clock.GetUtcNow();

        // PostgreSQL confirma la transacción antes de observar cancelación durante la fase de CommitAsync.
        var outcome = await leaseStore.TryCompleteAndActivateTenantAsync(
            acquired.Token,
            tenantId,
            clock,
            realProvisioningAdaptersUsed: true,
            realActivationEnabled: true,
            commitCts.Token,
            beforeCommitHook: null,
            commitOverride: async (tx, token) =>
            {
                await tx.CommitAsync(CancellationToken.None);
                await commitCts.CancelAsync();
                token.ThrowIfCancellationRequested();
            });

        Assert.Equal(TenantActivationStatus.AlreadyCompleted, outcome.Status);
        Assert.Equal(persistedAt, outcome.CompletedAtUtc);

        var snap = await ReadStateSnapshotAsync(dbConnectionString, tenantId, opId, ct);
        Assert.Equal(TenantOperationalStateExtensions.ActivaCode, snap.OperationalState);
        Assert.Equal(ProvisioningOperationStatusExtensions.CompletedCode, snap.OperationStatus);
        Assert.Equal(persistedAt, snap.CompletedAtUtc);
    }

    [Fact]
    public async Task Processor_RejectsSimulatedEvidenceAndPreservesDefaultDisabledActivationBarrier()
    {
        var ct = TestContext.Current.CancellationToken;
        var dbConnectionString = await CreateMigratedDbAsync("sim_barrier", ct);
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 11, 29, 13, 0, 0, TimeSpan.Zero));

        // 1. Con RealActivationEnabled = false (default) y adaptador real, permanece en AwaitingRealActivation + PENDIENTE_ADMIN.
        var (tenantDisabled, opDisabled) = await RegisterTenantAsync(dbConnectionString, "clinica-disabled", clock, ct);
        await using var db = fixture.CreateDbContext(dbConnectionString);
        var leaseStore = new ProvisioningLeaseStore(db);

        var processorDisabled = CreateProcessor(
            leaseStore,
            new FakeRealProvisioningExecutor("12121212-1212-4121-8121-121212121212"),
            clock,
            realActivationEnabled: false);

        var disabledCycle = await processorDisabled.ProcessNextAsync("worker-disabled", ct);
        Assert.Equal(ProvisioningCycleOutcome.AwaitingRealActivation, disabledCycle.Outcome);

        var disabledSnap = await ReadStateSnapshotAsync(dbConnectionString, tenantDisabled, opDisabled, ct);
        Assert.Equal(TenantOperationalStateExtensions.PendienteAdminCode, disabledSnap.OperationalState);
        Assert.Equal(ProvisioningOperationStatusExtensions.FailedRetryableCode, disabledSnap.OperationStatus);
        Assert.Equal("REAL_ACTIVATION_NOT_ENABLED", disabledSnap.LastErrorCode);

        // 2. Con RealActivationEnabled = true pero ejecutor simulado (SupportsRealProvisioning = false), rechaza sin activar.
        var (tenantSim, opSim) = await RegisterTenantAsync(dbConnectionString, "clinica-simulated", clock.GetUtcNow().AddMinutes(1), ct);
        var processorSim = CreateProcessor(
            leaseStore,
            new FakeSimulatedExecutor(),
            clock,
            realActivationEnabled: true);

        var simCycle = await processorSim.ProcessNextAsync("worker-sim", ct);
        Assert.Equal(ProvisioningCycleOutcome.SimulatedRejected, simCycle.Outcome);

        var simSnap = await ReadStateSnapshotAsync(dbConnectionString, tenantSim, opSim, ct);
        Assert.Equal(TenantOperationalStateExtensions.PendienteAdminCode, simSnap.OperationalState);
    }

    [Fact]
    public async Task ParkedRealActivationNotEnabled_ControlledResumptionAndCompletion_EnforcesAllGuards()
    {
        var ct = TestContext.Current.CancellationToken;
        var dbConnectionString = await CreateMigratedDbAsync("resume_parked", ct);
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 11, 29, 14, 0, 0, TimeSpan.Zero));
        var (tenantId, opId) = await RegisterTenantAsync(dbConnectionString, "clinica-parked", clock, ct);

        await using var db = fixture.CreateDbContext(dbConnectionString);
        var leaseStore = new ProvisioningLeaseStore(db);

        // Paso 1: Estacionar operación real en REAL_ACTIVATION_NOT_ENABLED (deshabilitado por defecto).
        var processorDisabled = CreateProcessor(
            leaseStore,
            new FakeRealProvisioningExecutor("34343434-3434-4343-8343-343434343434"),
            clock,
            realActivationEnabled: false);
        var parkedCycle = await processorDisabled.ProcessNextAsync("worker-park", ct);
        Assert.Equal(ProvisioningCycleOutcome.AwaitingRealActivation, parkedCycle.Outcome);

        // Paso 2: Si RealActivationEnabled sigue false, resume-operation debe rechazar.
        var resumeDisabledHandler = new ResumeProvisioningOperationHandler(
            leaseStore,
            new AssertZeroStagesExecutor(),
            clock,
            new ProvisioningWorkerOptions
            {
                Enabled = true,
                Mode = ProvisioningExecutionMode.CloudNativePg,
                RealActivationEnabled = false
            },
            NullLogger<ResumeProvisioningOperationHandler>.Instance);

        var disabledResumeResult = await resumeDisabledHandler.HandleAsync(opId, ct);
        Assert.False(disabledResumeResult.Resumed);
        Assert.Equal(ResumeProvisioningOperationOutcome.AlreadyResumedOrNoPendingStage, disabledResumeResult.Outcome);
        Assert.Contains("RealActivationEnabled=false", disabledResumeResult.Summary ?? string.Empty);

        // Paso 3: Con RealActivationEnabled = true, resume-operation re-encola sin activar directamente y sin reiniciar AttemptCount.
        var enabledOptions = new ProvisioningWorkerOptions
        {
            Enabled = true,
            Mode = ProvisioningExecutionMode.CloudNativePg,
            RealActivationEnabled = true
        };
        var zeroStageExecutor = new AssertZeroStagesExecutor();
        var resumeEnabledHandler = new ResumeProvisioningOperationHandler(
            leaseStore,
            zeroStageExecutor,
            clock,
            enabledOptions,
            NullLogger<ResumeProvisioningOperationHandler>.Instance);

        var resumed = await resumeEnabledHandler.HandleAsync(opId, ct);
        Assert.True(resumed.Resumed);
        Assert.Equal(ResumeProvisioningOperationOutcome.Resumed, resumed.Outcome);
        Assert.Null(resumed.NextStage);
        Assert.Equal(1, resumed.AttemptCount);

        // Sigue PENDIENTE_ADMIN hasta que el Worker adquiera lease y active atómicamente.
        var afterResumeSnap = await ReadStateSnapshotAsync(dbConnectionString, tenantId, opId, ct);
        Assert.Equal(TenantOperationalStateExtensions.PendienteAdminCode, afterResumeSnap.OperationalState);
        Assert.Equal(ProvisioningOperationStatusExtensions.FailedRetryableCode, afterResumeSnap.OperationStatus);

        // Segundo resume duplicado debe responder AlreadyResumedOrNoPendingStage.
        var duplicateResume = await resumeEnabledHandler.HandleAsync(opId, ct);
        Assert.False(duplicateResume.Resumed);
        Assert.Equal(ResumeProvisioningOperationOutcome.AlreadyResumedOrNoPendingStage, duplicateResume.Outcome);

        // Paso 4: Worker adquiere la operación re-encolada, no re-ejecuta ninguna etapa externa y activa atómicamente.
        var processorEnabled = CreateProcessor(leaseStore, zeroStageExecutor, clock, realActivationEnabled: true);
        var finalCycle = await processorEnabled.ProcessNextAsync("worker-finalize", ct);
        Assert.Equal(ProvisioningCycleOutcome.Completed, finalCycle.Outcome);
        Assert.Equal(0, zeroStageExecutor.InvocationCount);
        Assert.Equal(2, finalCycle.AttemptCount);

        var finalSnap = await ReadStateSnapshotAsync(dbConnectionString, tenantId, opId, ct);
        Assert.Equal(TenantOperationalStateExtensions.ActivaCode, finalSnap.OperationalState);
        Assert.Equal(ProvisioningOperationStatusExtensions.CompletedCode, finalSnap.OperationStatus);

        // Paso 5: Verificar rechazo de FAILED_TERMINAL y presupuesto agotado en otro tenant.
        var (_, terminalOpId) = await RegisterTenantAsync(dbConnectionString, "clinica-term", clock.GetUtcNow().AddMinutes(1), ct);
        await using (var updateConn = new NpgsqlConnection(dbConnectionString))
        {
            await updateConn.OpenAsync(ct);
            await using var cmd = new NpgsqlCommand(
                """
                UPDATE platform.tenant_provisioning_operations
                SET status = 'FAILED_TERMINAL',
                    manual_intervention_required = TRUE,
                    last_error_code = 'REAL_ACTIVATION_NOT_ENABLED',
                    attempt_count = 1,
                    last_attempt_at_utc = @utcNow
                WHERE id = @opId;
                """,
                updateConn);
            cmd.Parameters.AddWithValue("opId", terminalOpId);
            cmd.Parameters.AddWithValue("utcNow", clock.GetUtcNow());
            Assert.Equal(1, await cmd.ExecuteNonQueryAsync(ct));
        }

        var terminalReject = await resumeEnabledHandler.HandleAsync(terminalOpId, ct);
        Assert.False(terminalReject.Resumed);
        Assert.Equal(ResumeProvisioningOperationOutcome.InvalidStatusOrReason, terminalReject.Outcome);
    }

    private async Task<string> CreateMigratedDbAsync(string prefix, CancellationToken ct)
    {
        var dbConnectionString = await fixture.CreateEmptyDatabaseAsync($"plat05d_{prefix}_{Guid.NewGuid():N}", ct);
        await using var db = fixture.CreateDbContext(dbConnectionString);
        await db.Database.MigrateAsync(ct);
        return dbConnectionString;
    }

    private Task<(Guid TenantId, Guid OperationId)> RegisterTenantAsync(
        string dbConnectionString,
        string publicId,
        MutableTimeProvider clock,
        CancellationToken ct) =>
        RegisterTenantAsync(dbConnectionString, publicId, clock.GetUtcNow(), ct);

    private async Task<(Guid TenantId, Guid OperationId)> RegisterTenantAsync(
        string dbConnectionString,
        string publicId,
        DateTimeOffset nowUtc,
        CancellationToken ct)
    {
        await using var db = fixture.CreateDbContext(dbConnectionString);
        var handler = new RegisterTenantHandler(db, new FixedTimeProvider(nowUtc), NullLogger<RegisterTenantHandler>.Instance);
        var result = await handler.HandleAsync(
            new RegisterTenantCommand(
                publicId,
                $"Clínica {publicId}",
                $"contacto@{publicId}.test",
                MaxActiveAccounts: 25,
                InitialAdminFullName: "Dra. Admin Prueba",
                InitialAdminEmail: $"admin@{publicId}.test"),
            ct);

        Assert.Equal(RegisterTenantStatus.Created, result.Status);
        Assert.NotNull(result.Tenant);
        Assert.NotNull(result.Tenant.InitialProvisioning);
        return (result.Tenant.Id, result.Tenant.InitialProvisioning.OperationId);
    }

    private static async Task ConfirmAllStagesAndCryptoEvidenceAsync(
        ProvisioningLeaseStore leaseStore,
        ProvisioningLeaseToken token,
        DateTimeOffset utcNow,
        string adminAccountId,
        CancellationToken ct)
    {
        Assert.True(await leaseStore.TryRecordStageConfirmedAsync(
            token,
            ProvisioningStage.InfrastructureInstance,
            "saas-tenant-databases/pg-test@uid-test",
            utcNow,
            ct));
        Assert.True(await leaseStore.TryRecordStageConfirmedAsync(
            token,
            ProvisioningStage.ServiceDatabases,
            null,
            utcNow,
            ct));
        var fingerprint = Enumerable.Range(0, 32).Select(i => unchecked((byte)i)).ToArray();
        Assert.Equal(
            ClinicalKeyEvidencePersistStatus.Persisted,
            await leaseStore.TryPersistClinicalEncryptionKeyEvidenceAsync(token, 1u, fingerprint, utcNow, ct));
        Assert.True(await leaseStore.TryRecordStageConfirmedAsync(
            token,
            ProvisioningStage.ClinicalPreparation,
            "20261128_InitialClinical",
            utcNow,
            ct));
        Assert.True(await leaseStore.TryRecordStageConfirmedAsync(
            token,
            ProvisioningStage.IdentityPreparation,
            adminAccountId,
            utcNow,
            ct));
    }

    private static ProvisioningOperationProcessor CreateProcessor(
        ProvisioningLeaseStore leaseStore,
        IProvisioningStageExecutor stageExecutor,
        TimeProvider timeProvider,
        bool realActivationEnabled) =>
        new(
            leaseStore,
            stageExecutor,
            timeProvider,
            new ProvisioningWorkerOptions
            {
                Enabled = true,
                Mode = ProvisioningExecutionMode.CloudNativePg,
                RealActivationEnabled = realActivationEnabled,
                MaxAutomaticRetries = 3,
                LeaseDurationSeconds = 60,
                InitialRetryDelaySeconds = 10,
                MaxRetryDelaySeconds = 60
            },
            NullLogger<ProvisioningOperationProcessor>.Instance);

    private static async Task<(Guid TenantStamp, Guid OperationStamp)> ReadConcurrencyStampsAsync(
        string dbConnectionString,
        Guid tenantId,
        Guid operationId,
        CancellationToken ct)
    {
        await using var conn = new NpgsqlConnection(dbConnectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand(
            """
            SELECT t.concurrency_stamp, op.concurrency_stamp
            FROM platform.tenants AS t
            INNER JOIN platform.tenant_provisioning_operations AS op ON op.id = @opId
            WHERE t.id = @tenantId;
            """,
            conn);
        cmd.Parameters.AddWithValue("tenantId", tenantId);
        cmd.Parameters.AddWithValue("opId", operationId);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        Assert.True(await reader.ReadAsync(ct));
        return (reader.GetGuid(0), reader.GetGuid(1));
    }

    private static async Task<(string OperationalState, string OperationStatus, DateTimeOffset? CompletedAtUtc, string? LeaseOwner, string? LastErrorCode)>
        ReadStateSnapshotAsync(
            string dbConnectionString,
            Guid tenantId,
            Guid operationId,
            CancellationToken ct)
    {
        await using var conn = new NpgsqlConnection(dbConnectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand(
            """
            SELECT t.operational_state,
                   op.status,
                   op.completed_at_utc,
                   op.lease_owner,
                   op.last_error_code
            FROM platform.tenants AS t
            INNER JOIN platform.tenant_provisioning_operations AS op ON op.id = @opId
            WHERE t.id = @tenantId;
            """,
            conn);
        cmd.Parameters.AddWithValue("tenantId", tenantId);
        cmd.Parameters.AddWithValue("opId", operationId);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        Assert.True(await reader.ReadAsync(ct));
        return (
            reader.GetString(0),
            reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetFieldValue<DateTimeOffset>(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4));
    }

    private static async Task<RunningGrpcApiHost> StartGrpcApiHostAsync(
        string dbConnectionString,
        TimeProvider timeProvider,
        CancellationToken ct)
    {
        var (httpPort, grpcPort) = AllocateTwoDistinctPorts();
        var pki = InternalGrpcTestPkiBundle.Create();
        var app = PlatformHostFactory.CreateApiApplication(
            [
                $"--ConnectionStrings:PlatformDatabase={dbConnectionString}",
                $"--Ports:Http={httpPort}",
                "--InternalGrpc:Enabled=true",
                $"--InternalGrpc:Port={grpcPort}",
                $"--InternalGrpc:ServerCertificatePath={pki.ServerCertificatePath}",
                $"--InternalGrpc:ServerPrivateKeyPath={pki.ServerPrivateKeyPath}",
                $"--InternalGrpc:Consumers:Identity:ServiceKey={SyntheticTestServiceKey}"
            ],
            builder =>
            {
                builder.Services.Replace(ServiceDescriptor.Singleton(timeProvider));
            });

        await app.StartAsync(ct);
        var channel = pki.CreateTrustedChannel(grpcPort);
        return new RunningGrpcApiHost(app, channel, pki);
    }

    private static (int HttpPort, int GrpcPort) AllocateTwoDistinctPorts()
    {
        using var httpListener = new TcpListener(IPAddress.Loopback, 0);
        httpListener.Start();
        var httpPort = ((IPEndPoint)httpListener.LocalEndpoint).Port;

        using var grpcListener = new TcpListener(IPAddress.Loopback, 0);
        grpcListener.Start();
        var grpcPort = ((IPEndPoint)grpcListener.LocalEndpoint).Port;

        return (httpPort, grpcPort);
    }

    private sealed class RunningGrpcApiHost(WebApplication app, GrpcChannel channel, InternalGrpcTestPkiBundle pki) : IAsyncDisposable
    {
        private readonly CallInvoker _callInvoker = channel.CreateCallInvoker();

        public async Task<GetTenantAccessStateResponse> CallAsync(
            GetTenantAccessStateRequest request,
            string serviceKey,
            CancellationToken ct)
        {
            var headers = new Metadata { { InternalGrpcOptions.HeaderName, serviceKey } };
            return await _callInvoker
                .AsyncUnaryCall(GetTenantAccessStateMethod, null, new CallOptions(headers, cancellationToken: ct), request)
                .ResponseAsync;
        }

        public async ValueTask DisposeAsync()
        {
            channel.Dispose();
            await app.StopAsync();
            await app.DisposeAsync();
            pki.Dispose();
        }
    }

    private sealed class FakeRealProvisioningExecutor(string adminAccountId) : IProvisioningStageExecutor
    {
        public bool SupportsRealProvisioning => true;

        public bool SupportsStage(ProvisioningStage stage) => true;

        public async Task<ProvisioningStageResult> ExecuteStageAsync(
            ProvisioningStageContext context,
            CancellationToken cancellationToken)
        {
            if (context.Stage == ProvisioningStage.ClinicalPreparation && context.KeyEvidenceWriter is not null)
            {
                var fingerprint = Enumerable.Range(0, 32).Select(i => unchecked((byte)i)).ToArray();
                var persistStatus = await context.KeyEvidenceWriter.TryPersistAsync(1u, fingerprint, cancellationToken);
                if (persistStatus == ClinicalKeyEvidencePersistStatus.LeaseLost)
                {
                    return new ProvisioningStageResult(ProvisioningStageOutcomeKind.TransientFailure, "LEASE_LOST");
                }
            }

            return context.Stage switch
            {
                ProvisioningStage.InfrastructureInstance => new ProvisioningStageResult(
                    ProvisioningStageOutcomeKind.StageVerified,
                    TechnicalReference: $"saas-tenant-databases/pg-{context.TenantId:N}@uid-{context.TenantId:N}"),
                ProvisioningStage.ServiceDatabases => new ProvisioningStageResult(ProvisioningStageOutcomeKind.StageVerified),
                ProvisioningStage.ClinicalPreparation => new ProvisioningStageResult(
                    ProvisioningStageOutcomeKind.StageVerified,
                    TechnicalReference: "20261128_InitialClinical"),
                ProvisioningStage.IdentityPreparation => new ProvisioningStageResult(
                    ProvisioningStageOutcomeKind.StageVerified,
                    TechnicalReference: adminAccountId),
                _ => throw new ArgumentOutOfRangeException(nameof(context))
            };
        }
    }

    private sealed class FakeSimulatedExecutor : IProvisioningStageExecutor
    {
        public bool SupportsRealProvisioning => false;

        public Task<ProvisioningStageResult> ExecuteStageAsync(
            ProvisioningStageContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult(context.Stage switch
            {
                ProvisioningStage.InfrastructureInstance => new ProvisioningStageResult(
                    ProvisioningStageOutcomeKind.StageVerified,
                    TechnicalReference: "saas-tenant-databases/pg-sim@uid-sim"),
                ProvisioningStage.ServiceDatabases => new ProvisioningStageResult(ProvisioningStageOutcomeKind.StageVerified),
                ProvisioningStage.ClinicalPreparation => new ProvisioningStageResult(
                    ProvisioningStageOutcomeKind.StageVerified,
                    TechnicalReference: "sim-ver"),
                ProvisioningStage.IdentityPreparation => new ProvisioningStageResult(
                    ProvisioningStageOutcomeKind.StageVerified,
                    TechnicalReference: "45454545-4545-4454-8454-454545454545"),
                _ => new ProvisioningStageResult(ProvisioningStageOutcomeKind.SimulatedOnly)
            });
    }

    private sealed class AssertZeroStagesExecutor : IProvisioningStageExecutor
    {
        public int InvocationCount { get; private set; }

        public bool SupportsRealProvisioning => true;

        public bool SupportsStage(ProvisioningStage stage) => true;

        public Task<ProvisioningStageResult> ExecuteStageAsync(
            ProvisioningStageContext context,
            CancellationToken cancellationToken)
        {
            InvocationCount++;
            throw new InvalidOperationException($"Stage {context.Stage} should not be re-executed after all stages were confirmed.");
        }
    }

    private sealed class MutableTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset _utcNow = initialUtc;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }

    private sealed class FixedTimeProvider(DateTimeOffset fixedUtc) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => fixedUtc;
    }
}
