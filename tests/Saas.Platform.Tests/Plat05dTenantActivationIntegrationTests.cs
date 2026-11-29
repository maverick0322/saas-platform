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
    private const string SyntheticTestServiceKey = "plat05d-test-internal-service-key-0123456789";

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

        var detailBefore = await new GetTenantByIdHandler(db)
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

        // Después de activar: ACTIVA y MayAuthenticate = true en handlers y gRPC.
        var accessAfter = await new GetTenantAccessStateHandler(db, clock)
            .HandleAsync(GetTenantAccessStateQuery.ByTenantId(tenantId), ct);
        Assert.Equal(GetTenantAccessStateStatus.Found, accessAfter.Status);
        Assert.NotNull(accessAfter.Tenant);
        Assert.Equal(DomainOperationalState.Activa, accessAfter.Tenant.State);
        Assert.True(accessAfter.Tenant.MayAuthenticate);

        var detailAfter = await new GetTenantByIdHandler(db)
            .HandleAsync(new GetTenantByIdQuery(tenantId), ct);
        Assert.NotNull(detailAfter);
        Assert.Equal(DomainOperationalState.Activa, detailAfter.OperationalState);
        Assert.Equal(TenantOperationalStateExtensions.ActivaCode, detailAfter.OperationalStateCode);
        Assert.True(detailAfter.MayAuthenticate);
        Assert.NotNull(detailAfter.InitialProvisioning);
        Assert.Equal(ProvisioningOperationStatus.Completed, detailAfter.InitialProvisioning.Status);
        Assert.Equal(ProvisioningOperationStatusExtensions.CompletedCode, detailAfter.InitialProvisioning.StatusCode);
        Assert.Equal(clock.GetUtcNow(), detailAfter.InitialProvisioning.CompletedAtUtc);

        var grpcAfter = await grpcHost.CallAsync(
            new GetTenantAccessStateRequest { Slug = "clinica-plat05d-01" },
            SyntheticTestServiceKey,
            ct);
        Assert.Equal(ProtoOperationalState.Activa, grpcAfter.State);
        Assert.True(grpcAfter.MayAuthenticate);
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

        var result = await leaseStore.TryCompleteAndActivateTenantAsync(
            acquired.Token,
            tenantId,
            clock.GetUtcNow().AddSeconds(10),
            realProvisioningAdaptersUsed: true,
            realActivationEnabled: true,
            ct,
            beforeCommitHook: _ => throw new InvalidOperationException("Simulated crash right before SQL commit."));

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
            clock.GetUtcNow(),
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
            clock.GetUtcNow(),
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
            clock.GetUtcNow(),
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

        var firstActivatedAt = clock.GetUtcNow().AddSeconds(15);
        var first = await leaseStore.TryCompleteAndActivateTenantAsync(
            acquired.Token,
            tenantId,
            firstActivatedAt,
            realProvisioningAdaptersUsed: true,
            realActivationEnabled: true,
            ct);
        Assert.Equal(TenantActivationStatus.Activated, first.Status);
        Assert.Equal(firstActivatedAt, first.CompletedAtUtc);

        var stampsAfterFirst = await ReadConcurrencyStampsAsync(dbConnectionString, tenantId, opId, ct);

        // Reintento tardío sobre la pareja coherente COMPLETED + ACTIVA.
        var replay = await leaseStore.TryCompleteAndActivateTenantAsync(
            acquired.Token,
            tenantId,
            firstActivatedAt.AddMinutes(10),
            realProvisioningAdaptersUsed: true,
            realActivationEnabled: true,
            ct);
        Assert.Equal(TenantActivationStatus.AlreadyCompleted, replay.Status);
        Assert.Equal(firstActivatedAt, replay.CompletedAtUtc);

        var stampsAfterReplay = await ReadConcurrencyStampsAsync(dbConnectionString, tenantId, opId, ct);
        Assert.Equal(stampsAfterFirst, stampsAfterReplay);
    }

    [Fact]
    public async Task AtomicActivation_ReconcilesUncertainCommit_AcrossPersistedAndRolledBackOutcomes()
    {
        var ct = TestContext.Current.CancellationToken;
        var dbConnectionString = await CreateMigratedDbAsync("uncertain", ct);
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero));

        // Caso A: commit realmente persistió antes de perder respuesta de red -> AlreadyCompleted sin alterar completed_at_utc.
        var (tenantA, opA) = await RegisterTenantAsync(dbConnectionString, "clinica-uncertain-a", clock, ct);
        await using var db = fixture.CreateDbContext(dbConnectionString);
        var leaseStore = new ProvisioningLeaseStore(db);

        var leaseA = await leaseStore.TryAcquireNextAsync("worker-unc-a", clock.GetUtcNow(), TimeSpan.FromMinutes(2), 4, ct);
        Assert.NotNull(leaseA);
        await ConfirmAllStagesAndCryptoEvidenceAsync(leaseStore, leaseA.Token, clock.GetUtcNow(), "eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeee", ct);

        var persistedAt = clock.GetUtcNow().AddSeconds(5);
        var outcomeA = await leaseStore.TryCompleteAndActivateTenantAsync(
            leaseA.Token,
            tenantA,
            persistedAt,
            realProvisioningAdaptersUsed: true,
            realActivationEnabled: true,
            ct,
            beforeCommitHook: null,
            commitOverride: async (tx, token) =>
            {
                await tx.CommitAsync(token);
                throw new IOException("Simulated network drop reading commit ACK.");
            });

        Assert.Equal(TenantActivationStatus.AlreadyCompleted, outcomeA.Status);
        Assert.Equal(persistedAt, outcomeA.CompletedAtUtc);

        var snapA = await ReadStateSnapshotAsync(dbConnectionString, tenantA, opA, ct);
        Assert.Equal(TenantOperationalStateExtensions.ActivaCode, snapA.OperationalState);
        Assert.Equal(ProvisioningOperationStatusExtensions.CompletedCode, snapA.OperationStatus);
        Assert.Equal(persistedAt, snapA.CompletedAtUtc);

        // Caso B: commit abortado por TimeoutException -> TransientFailure y se completa sin re-ejecutar etapas confirmadas.
        var (tenantB, opB) = await RegisterTenantAsync(dbConnectionString, "clinica-uncertain-b", clock, ct);
        var leaseB = await leaseStore.TryAcquireNextAsync("worker-unc-b", clock.GetUtcNow(), TimeSpan.FromMinutes(2), 4, ct);
        Assert.NotNull(leaseB);
        await ConfirmAllStagesAndCryptoEvidenceAsync(leaseStore, leaseB.Token, clock.GetUtcNow(), "ffffffff-ffff-4fff-8fff-ffffffffffff", ct);

        var outcomeB = await leaseStore.TryCompleteAndActivateTenantAsync(
            leaseB.Token,
            tenantB,
            clock.GetUtcNow().AddSeconds(10),
            realProvisioningAdaptersUsed: true,
            realActivationEnabled: true,
            ct,
            beforeCommitHook: null,
            commitOverride: async (tx, token) =>
            {
                await tx.RollbackAsync(token);
                throw new TimeoutException("Simulated timeout waiting on commit response.");
            });

        Assert.Equal(TenantActivationStatus.TransientFailure, outcomeB.Status);
        Assert.Equal("ACTIVATION_COMMIT_NOT_PERSISTED", outcomeB.ErrorCode);

        // Reemplazamos el lease como FAILED_RETRYABLE manteniendo las 4 etapas CONFIRMED y verificamos que el Worker completa sin re-ejecutar etapas.
        Assert.True(await leaseStore.TryReleaseWithRecoverableFailureAsync(
            leaseB.Token,
            markStageVerificationRequired: null,
            errorCode: outcomeB.ErrorCode!,
            errorSummary: outcomeB.ErrorSummary!,
            utcNow: clock.GetUtcNow().AddSeconds(11),
            nextAttemptAtUtc: clock.GetUtcNow().AddSeconds(20),
            manualInterventionRequired: false,
            ct));

        clock.Advance(TimeSpan.FromSeconds(25));
        var noOpExecutor = new AssertZeroStagesExecutor();
        var processor = CreateProcessor(leaseStore, noOpExecutor, clock, realActivationEnabled: true);
        var finalCycle = await processor.ProcessNextAsync("worker-unc-retry", ct);

        Assert.Equal(ProvisioningCycleOutcome.Completed, finalCycle.Outcome);
        Assert.Equal(0, noOpExecutor.InvocationCount);
        var snapB = await ReadStateSnapshotAsync(dbConnectionString, tenantB, opB, ct);
        Assert.Equal(TenantOperationalStateExtensions.ActivaCode, snapB.OperationalState);
        Assert.Equal(ProvisioningOperationStatusExtensions.CompletedCode, snapB.OperationStatus);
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
        var app = PlatformHostFactory.CreateApiApplication(
            [
                $"--ConnectionStrings:PlatformDatabase={dbConnectionString}",
                $"--Ports:Http={httpPort}",
                "--InternalGrpc:Enabled=true",
                $"--InternalGrpc:Port={grpcPort}",
                $"--InternalGrpc:InternalServiceKey={SyntheticTestServiceKey}"
            ],
            builder =>
            {
                builder.Services.Replace(ServiceDescriptor.Singleton(timeProvider));
            });

        await app.StartAsync(ct);
        var channel = GrpcChannel.ForAddress($"http://127.0.0.1:{grpcPort}");
        return new RunningGrpcApiHost(app, channel);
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

    private sealed class RunningGrpcApiHost(WebApplication app, GrpcChannel channel) : IAsyncDisposable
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
