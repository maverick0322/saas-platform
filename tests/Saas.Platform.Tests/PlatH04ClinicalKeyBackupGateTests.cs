using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Saas.Contracts.PlatformClinical.V1;
using Saas.Contracts.PlatformIdentity.V1;
using Saas.Platform.Api.Domain;
using Saas.Platform.Api.Features.Provisioning;
using Saas.Platform.Api.Features.Tenants.AdminHttp;
using Saas.Platform.Api.Features.Tenants.RegisterTenant;
using Xunit;

namespace Saas.Platform.Tests;

public sealed class PlatH04ClinicalKeyBackupGateTests(PostgreSqlFixture fixture)
    : IClassFixture<PostgreSqlFixture>
{
    private const string SyntheticClinicalServiceKey = "SyntheticClinicalInternalKey2026!";

    [Fact]
    public void Options_RequireCleanBackupEvidenceDirectoryWhenClinicalEnabled_AndCatalogMapsErrorCode()
    {
        var cnpg = new CloudNativePgOptions();

        var missingDir = new ClinicalPreparationOptions
        {
            Enabled = true,
            GrpcAddress = "https://clinical-api.internal:8093",
            InternalServiceKey = SyntheticClinicalServiceKey,
            BackupEvidenceDirectory = "   ",
            EncryptionKeySecret = new ServiceDistributionSecretOptions { Namespace = "saas-vital", Name = "clinical-keys" }
        };
        Assert.Throws<InvalidOperationException>(() => missingDir.Validate(cnpg));

        var traversalDir = new ClinicalPreparationOptions
        {
            Enabled = true,
            GrpcAddress = "https://clinical-api.internal:8093",
            InternalServiceKey = SyntheticClinicalServiceKey,
            BackupEvidenceDirectory = "/etc/saas/../escape",
            EncryptionKeySecret = new ServiceDistributionSecretOptions { Namespace = "saas-vital", Name = "clinical-keys" }
        };
        Assert.Throws<InvalidOperationException>(() => traversalDir.Validate(cnpg));

        var catalogSummary = ProvisioningAdministrativeErrorCatalog.ResolveControlledSummary(
            "CLINICAL_KEY_BACKUP_REQUIRED",
            ProvisioningOperationStatus.FailedRetryable,
            manualInterventionRequired: true);
        Assert.NotNull(catalogSummary);
        Assert.Contains("backup evidence", catalogSummary, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Validator_AcceptsStrictValidReceipt_AndRejectsAllInvalidEvidenceCases()
    {
        var tenantId = Guid.Parse("11111111-2222-4333-8444-555555555555");
        var operationId = Guid.Parse("aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee");
        const uint keyVersion = 1u;
        var rawKey = Enumerable.Range(0, 32).Select(i => unchecked((byte)i)).ToArray();
        var fingerprint = ClinicalEncryptionKeyFingerprint.Compute(tenantId, keyVersion, rawKey);
        var fpHex = Convert.ToHexStringLower(fingerprint);
        var artifactSha = new string('c', 64);

        using var dir = new TempEvidenceDirectory();
        var options = new ClinicalPreparationOptions
        {
            Enabled = true,
            GrpcAddress = "https://clinical-api.internal:8093",
            InternalServiceKey = SyntheticClinicalServiceKey,
            BackupEvidenceDirectory = dir.Path,
            EncryptionKeySecret = new ServiceDistributionSecretOptions { Namespace = "saas-vital", Name = "clinical-keys" }
        };
        var validator = new ClinicalKeyBackupEvidenceValidator(options);

        // 1. Inexistente
        AssertInvalid("BACKUP_EVIDENCE_NOT_FOUND");

        // 2. Comprobante válido
        dir.WriteText(
            tenantId,
            keyVersion,
            BuildJson(
                schemaVersion: 1,
                tenantId: tenantId.ToString("D"),
                operationId: operationId.ToString("D"),
                keyVersion: keyVersion,
                keyFingerprint: fpHex,
                backupId: "bkp-20261129-001",
                encryptedArtifactSha256: artifactSha,
                restorationVerifiedAtUtc: "2026-11-29T18:00:00Z"));
        var valid = validator.Validate(tenantId, operationId, keyVersion, fingerprint);
        Assert.True(valid.IsValid);

        // 3. JSON malformado
        dir.WriteText(tenantId, keyVersion, "{ invalid-json ");
        AssertInvalid("BACKUP_EVIDENCE_MALFORMED_JSON");

        // 4. Tamaño excesivo
        dir.WriteText(tenantId, keyVersion, new string(' ', ClinicalKeyBackupEvidenceValidator.MaxEvidenceFileBytes + 10));
        AssertInvalid("BACKUP_EVIDENCE_OVERSIZED");

        // 5. Propiedad duplicada
        var duplicateJson = $$"""
            {
              "schemaVersion": 1,
              "tenantId": "{{tenantId:D}}",
              "operationId": "{{operationId:D}}",
              "keyVersion": 1,
              "keyVersion": 2,
              "keyFingerprint": "{{fpHex}}",
              "backupId": "bkp-dup",
              "encryptedArtifactSha256": "{{artifactSha}}",
              "restorationVerifiedAtUtc": "2026-11-29T18:00:00Z"
            }
            """;
        dir.WriteText(tenantId, keyVersion, duplicateJson);
        AssertInvalid("BACKUP_EVIDENCE_DUPLICATE_PROPERTY");

        // 6. Propiedad extra prohibida (ej. clave AES o ruta)
        var extraFieldJson = $$"""
            {
              "schemaVersion": 1,
              "tenantId": "{{tenantId:D}}",
              "operationId": "{{operationId:D}}",
              "keyVersion": 1,
              "keyFingerprint": "{{fpHex}}",
              "backupId": "bkp-extra",
              "encryptedArtifactSha256": "{{artifactSha}}",
              "restorationVerifiedAtUtc": "2026-11-29T18:00:00Z",
              "rawAesKey": "forbidden"
            }
            """;
        dir.WriteText(tenantId, keyVersion, extraFieldJson);
        AssertInvalid("BACKUP_EVIDENCE_UNKNOWN_PROPERTY");

        // 7. Esquema desconocido
        dir.WriteText(tenantId, keyVersion, BuildJson(2, tenantId.ToString("D"), operationId.ToString("D"), 1, fpHex, "bkp-1", artifactSha, "2026-11-29T18:00:00Z"));
        AssertInvalid("BACKUP_EVIDENCE_UNSUPPORTED_SCHEMA");

        // 8. Tenant incorrecto
        dir.WriteText(tenantId, keyVersion, BuildJson(1, Guid.NewGuid().ToString("D"), operationId.ToString("D"), 1, fpHex, "bkp-1", artifactSha, "2026-11-29T18:00:00Z"));
        AssertInvalid("BACKUP_EVIDENCE_TENANT_MISMATCH");

        // 9. Operación incorrecta
        dir.WriteText(tenantId, keyVersion, BuildJson(1, tenantId.ToString("D"), Guid.NewGuid().ToString("D"), 1, fpHex, "bkp-1", artifactSha, "2026-11-29T18:00:00Z"));
        AssertInvalid("BACKUP_EVIDENCE_OPERATION_MISMATCH");

        // 10. Versión incorrecta
        dir.WriteText(tenantId, keyVersion, BuildJson(1, tenantId.ToString("D"), operationId.ToString("D"), 2, fpHex, "bkp-1", artifactSha, "2026-11-29T18:00:00Z"));
        AssertInvalid("BACKUP_EVIDENCE_KEY_VERSION_MISMATCH");

        // 11. Huella incompatible
        var wrongFpHex = new string('d', 64);
        dir.WriteText(tenantId, keyVersion, BuildJson(1, tenantId.ToString("D"), operationId.ToString("D"), 1, wrongFpHex, "bkp-1", artifactSha, "2026-11-29T18:00:00Z"));
        AssertInvalid("BACKUP_EVIDENCE_FINGERPRINT_MISMATCH");

        // 12. Identificador de respaldo ausente / vacío
        dir.WriteText(tenantId, keyVersion, BuildJson(1, tenantId.ToString("D"), operationId.ToString("D"), 1, fpHex, "   ", artifactSha, "2026-11-29T18:00:00Z"));
        AssertInvalid("BACKUP_EVIDENCE_INVALID_BACKUP_ID");

        // 13. Hash de artefacto inválido
        dir.WriteText(tenantId, keyVersion, BuildJson(1, tenantId.ToString("D"), operationId.ToString("D"), 1, fpHex, "bkp-1", "not-sha256", "2026-11-29T18:00:00Z"));
        AssertInvalid("BACKUP_EVIDENCE_INVALID_ARTIFACT_HASH");

        // 14. Fecha inválida o sin designador UTC
        dir.WriteText(tenantId, keyVersion, BuildJson(1, tenantId.ToString("D"), operationId.ToString("D"), 1, fpHex, "bkp-1", artifactSha, "2026-11-29T18:00:00-06:00"));
        AssertInvalid("BACKUP_EVIDENCE_INVALID_TIMESTAMP");

        dir.WriteText(tenantId, keyVersion, BuildJson(1, tenantId.ToString("D"), operationId.ToString("D"), 1, fpHex, "bkp-1", artifactSha, "invalid-date"));
        AssertInvalid("BACKUP_EVIDENCE_INVALID_TIMESTAMP");

        void AssertInvalid(string expectedReason)
        {
            var res = validator.Validate(tenantId, operationId, keyVersion, fingerprint);
            Assert.False(res.IsValid);
            Assert.Equal(expectedReason, res.ReasonCode);
        }
    }

    [Fact]
    public async Task AutoBackupEvidenceEnabled_GeneratesValidReceiptAndCompletesClinicalPreparation()
    {
        var ct = TestContext.Current.CancellationToken;
        var tenantId = Guid.Parse("22222222-3333-4444-8555-666666666666");
        var operationId = Guid.Parse("bbbbbbbb-cccc-4ddd-8eee-ffffffffffff");
        var infraRef = $"saas-tenant-databases/{CloudNativePgClusterSpec.BuildClusterName(tenantId)}@11111111-2222-4333-8444-555555555555";

        using var dir = new TempEvidenceDirectory();
        var clinicalCalls = 0;
        var clinicalClient = new ScriptedClinicalGrpcClient(req =>
        {
            clinicalCalls++;
            return GrpcProvisioningCallResult<EnsureClinicalTenantReadyResponse>.Success(new EnsureClinicalTenantReadyResponse
            {
                TenantId = req.TenantId,
                OperationId = req.OperationId,
                ProvisioningRequestId = req.ProvisioningRequestId,
                InfrastructureResourceRef = req.InfrastructureResourceRef,
                Status = ClinicalProvisioningStatus.Ready,
                MigrationVersion = "20261208010101_InitialClinicalSchema",
                EncryptionKeyVersion = req.EncryptionKeyVersion,
                EncryptionKeyFingerprint = req.EncryptionKeyFingerprint
            });
        });

        // 1. Default AutoBackupEvidenceEnabled = false sigue bloqueando en H-04.
        var disabledOptions = CreateEnabledClinicalOptions(dir.Path);
        Assert.False(disabledOptions.AutoBackupEvidenceEnabled);
        var disabledKeyProvisioner = new ClinicalEncryptionKeyProvisioner(
            new InMemoryClinicalKeySecretClient(disabledOptions),
            NullLogger<ClinicalEncryptionKeyProvisioner>.Instance);
        var disabledHandler = new ClinicalPreparationStageHandler(
            disabledKeyProvisioner,
            new ClinicalKeyBackupEvidenceValidator(disabledOptions),
            clinicalClient,
            disabledOptions,
            NullLogger<ClinicalPreparationStageHandler>.Instance);

        var baseContext = new ProvisioningStageContext(
            OperationId: operationId,
            TenantId: tenantId,
            TenantPublicId: "clinica-auto-h04",
            TenantName: "Clínica Auto H04",
            ProvisioningRequestId: "req-auto-h04",
            InitialAdminFullName: "Admin Auto",
            InitialAdminEmail: "admin@auto.demo",
            Stage: ProvisioningStage.ClinicalPreparation,
            RequiresVerification: false,
            AttemptCount: 1,
            InfrastructureResourceRef: infraRef,
            ClinicalMigrationVersion: null,
            InitialAdminAccountId: null,
            KeyEvidenceWriter: new InMemoryKeyEvidenceWriter());

        var blockedResult = await disabledHandler.ExecuteAsync(baseContext, ct);
        Assert.Equal(ProvisioningStageOutcomeKind.BackupEvidenceRequired, blockedResult.Outcome);
        Assert.Equal("CLINICAL_KEY_BACKUP_REQUIRED", blockedResult.ErrorCode);
        Assert.Equal(0, clinicalCalls);

        // 2. Con AutoBackupEvidenceEnabled = true escribe artefacto + comprobante y completa ClinicalPreparation.
        var autoOptions = CreateEnabledClinicalOptions(dir.Path);
        autoOptions.AutoBackupEvidenceEnabled = true;
        var autoHandler = new ClinicalPreparationStageHandler(
            new ClinicalEncryptionKeyProvisioner(
                new InMemoryClinicalKeySecretClient(autoOptions),
                NullLogger<ClinicalEncryptionKeyProvisioner>.Instance),
            new ClinicalKeyBackupEvidenceValidator(autoOptions),
            clinicalClient,
            autoOptions,
            NullLogger<ClinicalPreparationStageHandler>.Instance);

        var completedResult = await autoHandler.ExecuteAsync(baseContext, ct);
        Assert.Equal(ProvisioningStageOutcomeKind.StageVerified, completedResult.Outcome);
        Assert.Equal(1, clinicalCalls);

        var expectedReceipt = Path.Combine(
            dir.Path,
            ClinicalKeyBackupEvidenceValidator.BuildEvidenceFileName(
                tenantId,
                TenantProvisioningOperation.InitialClinicalEncryptionKeyVersion));
        Assert.True(File.Exists(expectedReceipt));
    }

    [Fact]
    public async Task BarrierAndControlledResume_BlocksClinicalWithoutReceipt_PreservesState_AndCompletesAfterValidResumption()
    {
        var ct = TestContext.Current.CancellationToken;
        var dbConnectionString = await CreateMigratedDbAsync("gate_flow", ct);
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 11, 29, 17, 30, 0, TimeSpan.Zero));
        var (tenantId, opId, infraRef) = await SeedConfirmedInfraAndDatabasesAsync(dbConnectionString, "clinica-h04-flow", clock, ct);

        using var dir = new TempEvidenceDirectory();
        var clinicalOptions = CreateEnabledClinicalOptions(dir.Path);
        var identityOptions = CreateEnabledIdentityOptions();
        var k8sClient = new InMemoryClinicalKeySecretClient(clinicalOptions);
        var keyProvisioner = new ClinicalEncryptionKeyProvisioner(k8sClient, NullLogger<ClinicalEncryptionKeyProvisioner>.Instance);
        var backupValidator = new ClinicalKeyBackupEvidenceValidator(clinicalOptions);

        var clinicalRpcCalls = 0;
        var clinicalClient = new ScriptedClinicalGrpcClient(req =>
        {
            clinicalRpcCalls++;
            return GrpcProvisioningCallResult<EnsureClinicalTenantReadyResponse>.Success(new EnsureClinicalTenantReadyResponse
            {
                TenantId = req.TenantId,
                OperationId = req.OperationId,
                ProvisioningRequestId = req.ProvisioningRequestId,
                InfrastructureResourceRef = req.InfrastructureResourceRef,
                Status = ClinicalProvisioningStatus.Ready,
                MigrationVersion = "20261129043333_InitialClinicalSchema",
                EncryptionKeyVersion = req.EncryptionKeyVersion,
                EncryptionKeyFingerprint = req.EncryptionKeyFingerprint
            });
        });

        var identityAdminId = Guid.Parse("77777777-8888-4999-aaaa-bbbbbbbbbbbb");
        var identityClient = new ScriptedIdentityGrpcClient(req =>
            GrpcProvisioningCallResult<ProvisionInitialClinicAdminResponse>.Success(new ProvisionInitialClinicAdminResponse
            {
                TenantId = req.TenantId,
                ProvisioningRequestId = req.ProvisioningRequestId,
                InitialAdminAccountId = identityAdminId.ToString("D"),
                Status = ProvisioningStatus.Ready,
                EvaluatedAtGmt6 = "2026-11-29T11:30:00-06:00",
                TemporaryPasswordEmailSent = true
            }));

        var stageExecutor = CreateRealExecutor(
            keyProvisioner,
            backupValidator,
            clinicalClient,
            identityClient,
            clinicalOptions,
            identityOptions,
            clock);

        var workerOptions = new ProvisioningWorkerOptions
        {
            Enabled = true,
            Mode = ProvisioningExecutionMode.CloudNativePg,
            RealActivationEnabled = false,
            MaxAutomaticRetries = 3,
            LeaseDurationSeconds = 60
        };

        // 1. Ejecución inicial sin comprobante de respaldo: genera y distribuye clave, bloquea RPC y estaciona durablemente.
        await using (var db1 = fixture.CreateDbContext(dbConnectionString))
        {
            var processor = new ProvisioningOperationProcessor(
                new ProvisioningLeaseStore(db1),
                stageExecutor,
                clock,
                workerOptions,
                NullLogger<ProvisioningOperationProcessor>.Instance);

            var cycle1 = await processor.ProcessNextAsync("worker-h04-1", ct);
            Assert.Equal(ProvisioningCycleOutcome.AwaitingClinicalKeyBackup, cycle1.Outcome);
            Assert.Equal(ProvisioningStage.ClinicalPreparation, cycle1.LastStage);

            // Sin reintentos automáticos inmediatos mientras falte evidencia administrativa.
            clock.Advance(TimeSpan.FromMinutes(30));
            var idleCycle = await processor.ProcessNextAsync("worker-h04-idle", ct);
            Assert.Equal(ProvisioningCycleOutcome.Idle, idleCycle.Outcome);
        }

        Assert.Equal(0, clinicalRpcCalls);
        Assert.Equal(1, k8sClient.ReplaceCalls);
        var entryKey = ClinicalEncryptionKeyFingerprint.BuildSecretEntryKey(tenantId, 1u);
        Assert.True(k8sClient.Data.TryGetValue(entryKey, out var originalBase64Key));
        Assert.True(ClinicalEncryptionKeyFingerprint.TryDecodeCanonicalBase64Key(originalBase64Key!, out var originalRawKey));
        var expectedFingerprint = ClinicalEncryptionKeyFingerprint.Compute(tenantId, 1u, originalRawKey);

        await using (var verifyDb = fixture.CreateDbContext(dbConnectionString))
        {
            var op = await verifyDb.TenantProvisioningOperations.AsNoTracking().SingleAsync(o => o.Id == opId, ct);
            var tenant = await verifyDb.Tenants.AsNoTracking().SingleAsync(t => t.Id == tenantId, ct);

            Assert.Equal(ProvisioningOperationStatus.FailedRetryable, op.Status);
            Assert.Equal("CLINICAL_KEY_BACKUP_REQUIRED", op.LastErrorCode);
            Assert.True(op.ManualInterventionRequired);
            Assert.Null(op.NextAttemptAtUtc);
            Assert.Null(op.LeaseOwner);
            Assert.Null(op.LeaseUntilUtc);
            Assert.Equal(1, op.AttemptCount);
            Assert.Equal(1L, op.LeaseVersion);
            Assert.Equal(ProvisioningStageState.Confirmed, op.InfrastructureStageState);
            Assert.Equal(ProvisioningStageState.Confirmed, op.ServiceDatabasesStageState);
            Assert.Equal(ProvisioningStageState.Pending, op.ClinicalStageState);
            Assert.Equal(infraRef, op.InfrastructureResourceRef);
            Assert.Equal(1u, op.ClinicalEncryptionKeyVersion);
            Assert.Equal(expectedFingerprint, op.ClinicalEncryptionKeyFingerprint);
            Assert.Equal(Saas.Platform.Api.Domain.TenantOperationalState.PendienteAdmin, tenant.OperationalState);
        }

        // 2. Reanudación rechazada sin evidencia y con evidencia inválida, sin consumir AttemptCount.
        await using (var resumeDb = fixture.CreateDbContext(dbConnectionString))
        {
            var resumeHandler = new ResumeProvisioningOperationHandler(
                new ProvisioningLeaseStore(resumeDb),
                stageExecutor,
                clock,
                workerOptions,
                NullLogger<ResumeProvisioningOperationHandler>.Instance,
                backupValidator);

            var rejectMissing = await resumeHandler.HandleAsync(opId, ct);
            Assert.False(rejectMissing.Resumed);
            Assert.Equal(ResumeProvisioningOperationOutcome.ClinicalKeyBackupEvidenceRequired, rejectMissing.Outcome);
            Assert.Equal(1, rejectMissing.AttemptCount);

            dir.WriteText(
                tenantId,
                1u,
                BuildJson(1, tenantId.ToString("D"), opId.ToString("D"), 1, new string('0', 64), "bkp-bad", new string('e', 64), "2026-11-29T18:00:00Z"));
            var rejectWrongFp = await resumeHandler.HandleAsync(opId, ct);
            Assert.False(rejectWrongFp.Resumed);
            Assert.Equal(ResumeProvisioningOperationOutcome.ClinicalKeyBackupEvidenceRequired, rejectWrongFp.Outcome);

            // 3. Escribir comprobante válido -> resume-operation re-encola aún con RealActivationEnabled = false.
            dir.WriteText(
                tenantId,
                1u,
                BuildJson(
                    1,
                    tenantId.ToString("D"),
                    opId.ToString("D"),
                    1,
                    Convert.ToHexStringLower(expectedFingerprint),
                    "bkp-valid-001",
                    new string('f', 64),
                    "2026-11-29T18:05:00Z"));

            var acceptedResume = await resumeHandler.HandleAsync(opId, ct);
            Assert.True(acceptedResume.Resumed);
            Assert.Equal(ResumeProvisioningOperationOutcome.Resumed, acceptedResume.Outcome);
            Assert.Equal(ProvisioningStage.ClinicalPreparation, acceptedResume.NextStage);
            Assert.Equal(1, acceptedResume.AttemptCount);
        }

        // 4. Worker adquiere nuevo lease, reutiliza exactamente la misma clave, revalida e invoca Clinical una vez.
        await using (var db2 = fixture.CreateDbContext(dbConnectionString))
        {
            var processor = new ProvisioningOperationProcessor(
                new ProvisioningLeaseStore(db2),
                stageExecutor,
                clock,
                workerOptions,
                NullLogger<ProvisioningOperationProcessor>.Instance);

            var cycle2 = await processor.ProcessNextAsync("worker-h04-2", ct);
            Assert.Equal(ProvisioningCycleOutcome.AwaitingRealActivation, cycle2.Outcome);
        }

        Assert.Equal(1, clinicalRpcCalls);
        Assert.Equal(1, k8sClient.ReplaceCalls);
        Assert.Equal(originalBase64Key, k8sClient.Data[entryKey]);

        await using (var finalDb = fixture.CreateDbContext(dbConnectionString))
        {
            var finalOp = await finalDb.TenantProvisioningOperations.AsNoTracking().SingleAsync(o => o.Id == opId, ct);
            Assert.Equal(ProvisioningStageState.Confirmed, finalOp.ClinicalStageState);
            Assert.Equal(ProvisioningStageState.Confirmed, finalOp.IdentityStageState);
            Assert.Equal("20261129043333_InitialClinicalSchema", finalOp.ClinicalMigrationVersion);
            Assert.Equal(2, finalOp.AttemptCount);
            Assert.Equal(2L, finalOp.LeaseVersion);
        }
    }

    [Fact]
    public async Task RevalidationOnWorkerExecution_WhenEvidenceRemovedAfterResume_ReParksSafelyWithoutCallingClinical()
    {
        var ct = TestContext.Current.CancellationToken;
        var dbConnectionString = await CreateMigratedDbAsync("removed_after_resume", ct);
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 11, 29, 18, 0, 0, TimeSpan.Zero));
        var (tenantId, opId, _) = await SeedConfirmedInfraAndDatabasesAsync(dbConnectionString, "clinica-h04-tamper", clock, ct);

        using var dir = new TempEvidenceDirectory();
        var clinicalOptions = CreateEnabledClinicalOptions(dir.Path);
        var k8sClient = new InMemoryClinicalKeySecretClient(clinicalOptions);
        var keyProvisioner = new ClinicalEncryptionKeyProvisioner(k8sClient, NullLogger<ClinicalEncryptionKeyProvisioner>.Instance);
        var backupValidator = new ClinicalKeyBackupEvidenceValidator(clinicalOptions);

        var clinicalRpcCalls = 0;
        var clinicalClient = new ScriptedClinicalGrpcClient(_ =>
        {
            clinicalRpcCalls++;
            throw new InvalidOperationException("Clinical must not be called when evidence disappears before stage execution.");
        });

        var stageExecutor = CreateRealExecutor(
            keyProvisioner,
            backupValidator,
            clinicalClient,
            identityClient: null,
            clinicalOptions,
            identityOptions: null,
            clock);
        var workerOptions = new ProvisioningWorkerOptions { Enabled = true, Mode = ProvisioningExecutionMode.CloudNativePg };

        await using (var db = fixture.CreateDbContext(dbConnectionString))
        {
            var leaseStore = new ProvisioningLeaseStore(db);
            var processor = new ProvisioningOperationProcessor(leaseStore, stageExecutor, clock, workerOptions, NullLogger<ProvisioningOperationProcessor>.Instance);

            // Estaciona por falta de respaldo.
            var parkCycle = await processor.ProcessNextAsync("worker-park", ct);
            Assert.Equal(ProvisioningCycleOutcome.AwaitingClinicalKeyBackup, parkCycle.Outcome);

            var opAfterPark = await db.TenantProvisioningOperations.AsNoTracking().SingleAsync(o => o.Id == opId, ct);
            dir.WriteText(
                tenantId,
                1u,
                BuildJson(
                    1,
                    tenantId.ToString("D"),
                    opId.ToString("D"),
                    1,
                    Convert.ToHexStringLower(opAfterPark.ClinicalEncryptionKeyFingerprint!),
                    "bkp-temp",
                    new string('1', 64),
                    "2026-11-29T18:05:00Z"));

            var resumeHandler = new ResumeProvisioningOperationHandler(
                leaseStore,
                stageExecutor,
                clock,
                workerOptions,
                NullLogger<ResumeProvisioningOperationHandler>.Instance,
                backupValidator);
            Assert.True((await resumeHandler.HandleAsync(opId, ct)).Resumed);

            // Evidencia eliminada después de reanudar y antes de ejecutar en Worker.
            dir.Delete(tenantId, 1u);

            var reParkCycle = await processor.ProcessNextAsync("worker-recheck", ct);
            Assert.Equal(ProvisioningCycleOutcome.AwaitingClinicalKeyBackup, reParkCycle.Outcome);
            Assert.Equal(0, clinicalRpcCalls);

            var reloaded = await db.TenantProvisioningOperations.AsNoTracking().SingleAsync(o => o.Id == opId, ct);
            Assert.Equal(ProvisioningOperationStatus.FailedRetryable, reloaded.Status);
            Assert.Equal("CLINICAL_KEY_BACKUP_REQUIRED", reloaded.LastErrorCode);
            Assert.True(reloaded.ManualInterventionRequired);
            Assert.Equal(ProvisioningStageState.Pending, reloaded.ClinicalStageState);
            Assert.NotNull(reloaded.ClinicalEncryptionKeyFingerprint);
        }
    }

    [Fact]
    public async Task KeyLossAndLeaseLoss_EnforceFailClosedWithoutRegenerationOrStaleWrites()
    {
        var ct = TestContext.Current.CancellationToken;
        var dbConnectionString = await CreateMigratedDbAsync("key_lease_loss", ct);
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 11, 29, 18, 30, 0, TimeSpan.Zero));
        var (tenantId, opId, infraRef) = await SeedConfirmedInfraAndDatabasesAsync(dbConnectionString, "clinica-h04-loss", clock, ct);

        using var dir = new TempEvidenceDirectory();
        var clinicalOptions = CreateEnabledClinicalOptions(dir.Path);
        var rawKey = Enumerable.Range(0, 32).Select(i => unchecked((byte)i)).ToArray();
        var fp = ClinicalEncryptionKeyFingerprint.Compute(tenantId, 1u, rawKey);

        // 1. Pérdida de clave en K8s existiendo huella durable + recibo válido: fallo cerrado CLINICAL_KEY_RECOVERY_REQUIRED, cero regeneración y cero RPC.
        var emptyK8sClient = new InMemoryClinicalKeySecretClient(clinicalOptions);
        var backupValidator = new ClinicalKeyBackupEvidenceValidator(clinicalOptions);
        dir.WriteText(tenantId, 1u, BuildJson(1, tenantId.ToString("D"), opId.ToString("D"), 1, Convert.ToHexStringLower(fp), "bkp-loss", new string('2', 64), "2026-11-29T18:30:00Z"));

        var clinicalCalls = 0;
        var clinicalClient = new ScriptedClinicalGrpcClient(_ =>
        {
            clinicalCalls++;
            throw new InvalidOperationException("Clinical must never be called when AES key is missing.");
        });

        await using (var db = fixture.CreateDbContext(dbConnectionString))
        {
            var leaseStore = new ProvisioningLeaseStore(db);
            var acquired = await leaseStore.TryAcquireNextAsync("worker-seed-key", clock.GetUtcNow(), TimeSpan.FromMinutes(2), 4, ct);
            Assert.NotNull(acquired);
            Assert.Equal(
                ClinicalKeyEvidencePersistStatus.Persisted,
                await leaseStore.TryPersistClinicalEncryptionKeyEvidenceAsync(acquired.Token, 1u, fp, clock.GetUtcNow(), ct));
            Assert.True(await leaseStore.TryReleaseWithRecoverableFailureAsync(
                acquired.Token,
                null,
                "CLINICAL_KEY_BACKUP_REQUIRED",
                "Waiting for check.",
                clock.GetUtcNow(),
                clock.GetUtcNow(),
                manualInterventionRequired: false,
                ct));

            var handler = new ClinicalPreparationStageHandler(
                new ClinicalEncryptionKeyProvisioner(emptyK8sClient, NullLogger<ClinicalEncryptionKeyProvisioner>.Instance),
                backupValidator,
                clinicalClient,
                clinicalOptions,
                NullLogger<ClinicalPreparationStageHandler>.Instance);

            var stageExecutor = new CloudNativePgProvisioningStageExecutor(
                new UnusedClusterClient(),
                new CloudNativePgOptions(),
                clock,
                NullLogger<CloudNativePgProvisioningStageExecutor>.Instance,
                clinicalHandler: handler,
                clinicalOptions: clinicalOptions);

            var processor = new ProvisioningOperationProcessor(
                leaseStore,
                stageExecutor,
                clock,
                new ProvisioningWorkerOptions { Enabled = true, Mode = ProvisioningExecutionMode.CloudNativePg },
                NullLogger<ProvisioningOperationProcessor>.Instance);

            var failCycle = await processor.ProcessNextAsync("worker-recover", ct);
            Assert.Equal(ProvisioningCycleOutcome.TerminalFailed, failCycle.Outcome);
            Assert.Empty(emptyK8sClient.Data);
            Assert.Equal(0, clinicalCalls);

            var failedOp = await db.TenantProvisioningOperations.AsNoTracking().SingleAsync(o => o.Id == opId, ct);
            Assert.Equal(ProvisioningOperationStatus.FailedTerminal, failedOp.Status);
            Assert.Equal("CLINICAL_KEY_RECOVERY_REQUIRED", failedOp.LastErrorCode);

            // 2. Pérdida de lease: escritor obsoleto no puede estacionar ni modificar la fila tras expirar el lease.
            var (_, staleOpId, _) = await SeedConfirmedInfraAndDatabasesAsync(dbConnectionString, "clinica-h04-stale", clock, ct);
            var leaseA = await leaseStore.TryAcquireNextAsync("worker-stale-a", clock.GetUtcNow(), TimeSpan.FromSeconds(30), 4, ct);
            Assert.NotNull(leaseA);
            clock.Advance(TimeSpan.FromSeconds(45));
            var leaseB = await leaseStore.TryAcquireNextAsync("worker-fresh-b", clock.GetUtcNow(), TimeSpan.FromSeconds(60), 4, ct);
            Assert.NotNull(leaseB);

            var stalePark = await leaseStore.TryReleaseWithRecoverableFailureAsync(
                leaseA.Token,
                null,
                "CLINICAL_KEY_BACKUP_REQUIRED",
                "Stale worker must fail fence.",
                clock.GetUtcNow(),
                null,
                manualInterventionRequired: true,
                ct);
            Assert.False(stalePark);

            var activeOp = await db.TenantProvisioningOperations.AsNoTracking().SingleAsync(o => o.Id == staleOpId, ct);
            Assert.Equal("worker-fresh-b", activeOp.LeaseOwner);
            Assert.Equal(ProvisioningOperationStatus.InProgress, activeOp.Status);
            Assert.Null(activeOp.LastErrorCode);
            Assert.Equal(infraRef.Length > 0, activeOp.InfrastructureResourceRef is not null);
        }
    }

    private async Task<string> CreateMigratedDbAsync(string prefix, CancellationToken ct)
    {
        var dbConnectionString = await fixture.CreateEmptyDatabaseAsync($"plath04_{prefix}_{Guid.NewGuid():N}", ct);
        await using var db = fixture.CreateDbContext(dbConnectionString);
        await db.Database.MigrateAsync(ct);
        return dbConnectionString;
    }

    private async Task<(Guid TenantId, Guid OperationId, string InfraRef)> SeedConfirmedInfraAndDatabasesAsync(
        string dbConnectionString,
        string slug,
        MutableTimeProvider clock,
        CancellationToken ct)
    {
        await using var db = fixture.CreateDbContext(dbConnectionString);
        var register = new RegisterTenantHandler(db, new FixedTimeProvider(clock.GetUtcNow()), NullLogger<RegisterTenantHandler>.Instance);
        var created = await register.HandleAsync(
            new RegisterTenantCommand(
                slug,
                $"Clinica {slug}",
                $"contacto@{slug}.test",
                MaxActiveAccounts: 25,
                InitialAdminFullName: "Dra. Admin H04",
                InitialAdminEmail: $"admin@{slug}.test"),
            ct);

        Assert.Equal(RegisterTenantStatus.Created, created.Status);
        var tenantId = created.Tenant!.Id;
        var opId = created.Tenant.InitialProvisioning!.OperationId;
        var infraRef = $"saas-tenant-databases/{CloudNativePgClusterSpec.BuildClusterName(tenantId)}@84fb9b6c-b40a-4c85-b822-810907498f73";

        var leaseStore = new ProvisioningLeaseStore(db);
        var acquired = await leaseStore.TryAcquireNextAsync("worker-seed", clock.GetUtcNow(), TimeSpan.FromSeconds(60), 4, ct);
        Assert.NotNull(acquired);
        Assert.True(await leaseStore.TryRecordStageConfirmedAsync(acquired.Token, ProvisioningStage.InfrastructureInstance, infraRef, clock.GetUtcNow(), ct));
        Assert.True(await leaseStore.TryRecordStageConfirmedAsync(acquired.Token, ProvisioningStage.ServiceDatabases, null, clock.GetUtcNow(), ct));
        Assert.True(await leaseStore.TryReleaseWithRecoverableFailureAsync(
            acquired.Token,
            null,
            "ADAPTER_NOT_CONFIGURED",
            "Waiting for ClinicalPreparation.",
            clock.GetUtcNow(),
            clock.GetUtcNow(),
            manualInterventionRequired: false,
            ct));

        // Reset AttemptCount to 0 cleanly so Worker starts AttemptCount = 1 on ClinicalPreparation.
        await using var conn = new NpgsqlConnection(dbConnectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand(
            """
            UPDATE platform.tenant_provisioning_operations
            SET status = 'PENDING',
                attempt_count = 0,
                last_attempt_at_utc = NULL,
                last_error_code = NULL,
                last_error_summary = NULL,
                next_attempt_at_utc = NULL,
                lease_version = 0
            WHERE id = @opId;
            """,
            conn);
        cmd.Parameters.AddWithValue("opId", opId);
        Assert.Equal(1, await cmd.ExecuteNonQueryAsync(ct));

        return (tenantId, opId, infraRef);
    }

    private static ClinicalPreparationOptions CreateEnabledClinicalOptions(string evidenceDir) =>
        new()
        {
            Enabled = true,
            GrpcAddress = "https://clinical-api.internal:8093",
            InternalServiceKey = SyntheticClinicalServiceKey,
            DeadlineSeconds = 60,
            BackupEvidenceDirectory = evidenceDir,
            EncryptionKeySecret = new ServiceDistributionSecretOptions { Namespace = "saas-vital", Name = "clinical-keys" }
        };

    private static IdentityPreparationOptions CreateEnabledIdentityOptions() =>
        new()
        {
            Enabled = true,
            GrpcAddress = "https://identity-api.internal:8082",
            InternalServiceKey = "SyntheticIdentityInternalKey2026!",
            DeadlineSeconds = 5
        };

    private static CloudNativePgProvisioningStageExecutor CreateRealExecutor(
        ClinicalEncryptionKeyProvisioner keyProvisioner,
        ClinicalKeyBackupEvidenceValidator backupValidator,
        IClinicalProvisioningGrpcClient clinicalClient,
        IIdentityProvisioningGrpcClient? identityClient,
        ClinicalPreparationOptions clinicalOptions,
        IdentityPreparationOptions? identityOptions,
        TimeProvider clock)
    {
        var clinicalHandler = new ClinicalPreparationStageHandler(
            keyProvisioner,
            backupValidator,
            clinicalClient,
            clinicalOptions,
            NullLogger<ClinicalPreparationStageHandler>.Instance);

        var identityHandler = identityClient is null
            ? null
            : new IdentityPreparationStageHandler(identityClient, NullLogger<IdentityPreparationStageHandler>.Instance);

        return new CloudNativePgProvisioningStageExecutor(
            new UnusedClusterClient(),
            new CloudNativePgOptions(),
            clock,
            NullLogger<CloudNativePgProvisioningStageExecutor>.Instance,
            clinicalHandler: clinicalHandler,
            identityHandler: identityHandler,
            clinicalOptions: clinicalOptions,
            identityOptions: identityOptions);
    }

    private static string BuildJson(
        int schemaVersion,
        string tenantId,
        string operationId,
        uint keyVersion,
        string keyFingerprint,
        string backupId,
        string encryptedArtifactSha256,
        string restorationVerifiedAtUtc) =>
        JsonSerializer.Serialize(new
        {
            schemaVersion,
            tenantId,
            operationId,
            keyVersion,
            keyFingerprint,
            backupId,
            encryptedArtifactSha256,
            restorationVerifiedAtUtc
        });

    private sealed class TempEvidenceDirectory : IDisposable
    {
        public string Path { get; }

        public TempEvidenceDirectory()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"plat-h04-test-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path);
        }

        public void WriteText(Guid tenantId, uint keyVersion, string content)
        {
            var filePath = System.IO.Path.Combine(Path, ClinicalKeyBackupEvidenceValidator.BuildEvidenceFileName(tenantId, keyVersion));
            File.WriteAllText(filePath, content);
        }

        public void Delete(Guid tenantId, uint keyVersion)
        {
            var filePath = System.IO.Path.Combine(Path, ClinicalKeyBackupEvidenceValidator.BuildEvidenceFileName(tenantId, keyVersion));
            if (File.Exists(filePath))
            {
                File.Delete(filePath);
            }
        }

        public void Dispose()
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
    }

    private sealed class UnusedClusterClient : ICloudNativePgClusterClient
    {
        public void EnsureInitialized() { }
        public Task<CloudNativePgGetResult> GetClusterAsync(string @namespace, string clusterName, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<CloudNativePgCreateResult> CreateClusterAsync(string @namespace, IReadOnlyDictionary<string, object?> manifest, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }

    private sealed class ScriptedClinicalGrpcClient(
        Func<EnsureClinicalTenantReadyRequest, GrpcProvisioningCallResult<EnsureClinicalTenantReadyResponse>> handler)
        : IClinicalProvisioningGrpcClient
    {
        public Task<GrpcProvisioningCallResult<EnsureClinicalTenantReadyResponse>> EnsureClinicalTenantReadyAsync(
            EnsureClinicalTenantReadyRequest request,
            CancellationToken cancellationToken)
            => Task.FromResult(handler(request));
    }

    private sealed class ScriptedIdentityGrpcClient(
        Func<ProvisionInitialClinicAdminRequest, GrpcProvisioningCallResult<ProvisionInitialClinicAdminResponse>> handler)
        : IIdentityProvisioningGrpcClient
    {
        public Task<GrpcProvisioningCallResult<ProvisionInitialClinicAdminResponse>> ProvisionInitialClinicAdminAsync(
            ProvisionInitialClinicAdminRequest request,
            CancellationToken cancellationToken)
            => Task.FromResult(handler(request));
    }

    private sealed class InMemoryClinicalKeySecretClient(ClinicalPreparationOptions options)
        : ICloudNativePgServiceDatabaseResourcesClient
    {
        private int _version = 1;
        public Dictionary<string, string> Data { get; } = new(StringComparer.Ordinal);
        public int ReplaceCalls { get; private set; }

        public Task<KubernetesResourceCallResult<KubernetesSecretSnapshot>> GetSecretAsync(string @namespace, string name, CancellationToken cancellationToken)
        {
            var snapshot = new KubernetesSecretSnapshot(
                options.EncryptionKeySecret.Name,
                options.EncryptionKeySecret.Namespace,
                "sec-uid",
                _version.ToString(),
                ServiceDatabaseTarget.OpaqueSecretType,
                null,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [CloudNativePgClusterSpec.ManagedByLabelKey] = CloudNativePgClusterSpec.ManagedByLabelValue,
                    [ServiceDatabaseTarget.PurposeLabelKey] = ClinicalEncryptionKeyFingerprint.EncryptionKeyPurposeLabelValue,
                    [ServiceDatabaseTarget.ServiceLabelKey] = ServiceDatabaseTarget.Clinical.ServiceKey
                },
                new Dictionary<string, string>(StringComparer.Ordinal),
                new Dictionary<string, string>(Data, StringComparer.Ordinal));

            return Task.FromResult(new KubernetesResourceCallResult<KubernetesSecretSnapshot>(
                KubernetesResourceCallStatus.Found,
                Snapshot: snapshot));
        }

        public Task<KubernetesResourceCallResult<KubernetesSecretSnapshot>> ReplaceSecretDataAsync(
            string @namespace,
            string name,
            KubernetesSecretSnapshot existingSnapshot,
            IReadOnlyDictionary<string, string> updatedData,
            CancellationToken cancellationToken)
        {
            ReplaceCalls++;
            _version++;
            Data.Clear();
            foreach (var entry in updatedData)
            {
                Data[entry.Key] = entry.Value;
            }

            return Task.FromResult(new KubernetesResourceCallResult<KubernetesSecretSnapshot>(
                KubernetesResourceCallStatus.Replaced,
                Snapshot: existingSnapshot with { ResourceVersion = _version.ToString(), Data = new Dictionary<string, string>(Data, StringComparer.Ordinal) }));
        }

        public Task<KubernetesResourceCallResult<CloudNativePgDatabaseRoleSnapshot>> GetDatabaseRoleAsync(string @namespace, string name, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<KubernetesResourceCallResult<CloudNativePgDatabaseRoleSnapshot>> CreateDatabaseRoleAsync(string @namespace, IReadOnlyDictionary<string, object?> manifest, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<KubernetesResourceCallResult<CloudNativePgDatabaseRoleSnapshot>> ReplaceDatabaseRoleAsync(string @namespace, string name, IReadOnlyDictionary<string, object?> manifest, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<KubernetesResourceCallResult<CloudNativePgDatabaseSnapshot>> GetDatabaseAsync(string @namespace, string name, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<KubernetesResourceCallResult<CloudNativePgDatabaseSnapshot>> CreateDatabaseAsync(string @namespace, IReadOnlyDictionary<string, object?> manifest, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<KubernetesResourceCallResult<KubernetesSecretSnapshot>> CreateBasicAuthSecretAsync(string @namespace, string name, IReadOnlyDictionary<string, string> labels, string username, string password, CancellationToken cancellationToken)
            => throw new NotSupportedException();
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

    private sealed class InMemoryKeyEvidenceWriter : IClinicalKeyEvidenceWriter
    {
        public Task<ClinicalKeyEvidencePersistStatus> TryPersistAsync(
            uint keyVersion,
            ReadOnlyMemory<byte> fingerprint,
            CancellationToken cancellationToken)
            => Task.FromResult(ClinicalKeyEvidencePersistStatus.Persisted);
    }
}
