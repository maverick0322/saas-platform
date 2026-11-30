using Google.Protobuf;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Saas.Contracts.PlatformClinical.V1;
using Saas.Contracts.PlatformIdentity.V1;
using Saas.Platform.Api.Domain;
using Saas.Platform.Api.Features.Provisioning;
using Saas.Platform.Api.Features.Tenants.RegisterTenant;
using Xunit;
using DomainTenantOperationalState = Saas.Platform.Api.Domain.TenantOperationalState;

namespace Saas.Platform.Tests;

public sealed class Plat05cProvisioningIntegrationTests(PostgreSqlFixture fixture)
    : IClassFixture<PostgreSqlFixture>
{
    [Fact]
    public async Task EfMigration_AppliesCleanlyOverExistingRecords_HasNoPendingChangesAndEnforcesKeyEvidenceConstraint()
    {
        var ct = TestContext.Current.CancellationToken;
        var dbConnectionString = await fixture.CreateEmptyDatabaseAsync(
            $"plat05c_mig_{Guid.NewGuid():N}",
            ct);

        var preMigTenantId = Guid.Parse("10101010-2020-3030-4040-505050505050");
        var preMigOpId = Guid.Parse("60606060-7070-8080-9090-a0a0a0a0a0a0");
        var nowUtc = new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);

        await using (var preMigContext = fixture.CreateDbContext(dbConnectionString))
        {
            await preMigContext.Database.MigrateAsync("20261124093133_AddTenantMaxActiveAccounts", ct);
        }

        await using (var seedConn = new NpgsqlConnection(dbConnectionString))
        {
            await seedConn.OpenAsync(ct);
            await using var seedCmd = new NpgsqlCommand(
                """
                INSERT INTO platform.tenants
                    (id, public_id, name, contact_email, max_active_accounts, operational_state, created_at_utc, updated_at_utc, concurrency_stamp)
                VALUES
                    (@tenantId, 'clinica-legacy-01', 'Clínica Pre-Migración', 'contacto@legacy01.test', 15, 'PENDIENTE_ADMIN', @utcNow, @utcNow, @stamp1);

                INSERT INTO platform.tenant_provisioning_operations
                    (id, tenant_id, provisioning_request_id, initial_admin_full_name, initial_admin_email, status, attempt_count, created_at_utc, updated_at_utc, concurrency_stamp, lease_version, manual_intervention_required, infrastructure_stage_state, service_databases_stage_state, clinical_stage_state, identity_stage_state)
                VALUES
                    (@opId, @tenantId, @reqId, 'Dr. Admin Previo', 'admin@legacy01.test', 'PENDING', 0, @utcNow, @utcNow, @stamp2, 0, FALSE, 'PENDING', 'PENDING', 'PENDING', 'PENDING');
                """,
                seedConn);
            seedCmd.Parameters.AddWithValue("tenantId", preMigTenantId);
            seedCmd.Parameters.AddWithValue("opId", preMigOpId);
            seedCmd.Parameters.AddWithValue("reqId", preMigOpId.ToString("D"));
            seedCmd.Parameters.AddWithValue("utcNow", nowUtc);
            seedCmd.Parameters.AddWithValue("stamp1", Guid.NewGuid());
            seedCmd.Parameters.AddWithValue("stamp2", Guid.NewGuid());
            await seedCmd.ExecuteNonQueryAsync(ct);
        }

        await using var postMigContext = fixture.CreateDbContext(dbConnectionString);
        await postMigContext.Database.MigrateAsync(ct);

        Assert.False(postMigContext.Database.HasPendingModelChanges());

        var existingOp = await postMigContext.TenantProvisioningOperations.SingleAsync(ct);
        Assert.Null(existingOp.ClinicalEncryptionKeyVersion);
        Assert.Null(existingOp.ClinicalEncryptionKeyFingerprint);

        // Database check constraint must reject partial or wrong-length cryptographic evidence.
        await using var npgsqlConn = new NpgsqlConnection(dbConnectionString);
        await npgsqlConn.OpenAsync(ct);
        await using var badCmd = new NpgsqlCommand(
            """
            UPDATE platform.tenant_provisioning_operations
            SET clinical_encryption_key_version = 1,
                clinical_encryption_key_fingerprint = decode('010203', 'hex')
            WHERE id = @id;
            """,
            npgsqlConn);
        badCmd.Parameters.AddWithValue("id", existingOp.Id);

        var pgEx = await Assert.ThrowsAsync<PostgresException>(() => badCmd.ExecuteNonQueryAsync(ct));
        Assert.Equal("23514", pgEx.SqlState);
    }

    [Fact]
    public async Task LeaseFencing_PreventsStaleWorkerFromPersistingKeyEvidenceOrOverwritingExistingEvidence()
    {
        var ct = TestContext.Current.CancellationToken;
        var dbConnectionString = await CreateMigratedDbAsync("lease_key", ct);
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 11, 29, 2, 0, 0, TimeSpan.Zero));
        var (tenantId, opId, _) = await RegisterTenantAsync(dbConnectionString, "clinica-fence-key", clock, ct);

        await using var dbA = fixture.CreateDbContext(dbConnectionString);
        await using var dbB = fixture.CreateDbContext(dbConnectionString);
        var storeA = new ProvisioningLeaseStore(dbA);
        var storeB = new ProvisioningLeaseStore(dbB);

        var leaseA = await storeA.TryAcquireNextAsync("worker-a", clock.GetUtcNow(), TimeSpan.FromSeconds(30), 4, ct);
        Assert.NotNull(leaseA);

        clock.Advance(TimeSpan.FromSeconds(40));
        var leaseB = await storeB.TryAcquireNextAsync("worker-b", clock.GetUtcNow(), TimeSpan.FromSeconds(30), 4, ct);
        Assert.NotNull(leaseB);

        var fpA = Enumerable.Repeat((byte)0xAA, 32).ToArray();
        var fpB = Enumerable.Repeat((byte)0xBB, 32).ToArray();

        // Stale worker A cannot persist cryptographic evidence.
        var staleStatus = await storeA.TryPersistClinicalEncryptionKeyEvidenceAsync(
            leaseA.Token,
            1u,
            fpA,
            clock.GetUtcNow(),
            ct);
        Assert.Equal(ClinicalKeyEvidencePersistStatus.LeaseLost, staleStatus);

        // Active worker B persists evidence once; second call detects AlreadyPresentConflict without overwriting.
        var validStatus = await storeB.TryPersistClinicalEncryptionKeyEvidenceAsync(
            leaseB.Token,
            1u,
            fpB,
            clock.GetUtcNow(),
            ct);
        Assert.Equal(ClinicalKeyEvidencePersistStatus.Persisted, validStatus);

        var conflictStatus = await storeB.TryPersistClinicalEncryptionKeyEvidenceAsync(
            leaseB.Token,
            2u,
            fpA,
            clock.GetUtcNow(),
            ct);
        Assert.Equal(ClinicalKeyEvidencePersistStatus.AlreadyPresentConflict, conflictStatus);

        await using var verifyDb = fixture.CreateDbContext(dbConnectionString);
        var persisted = await verifyDb.TenantProvisioningOperations.SingleAsync(o => o.Id == opId, ct);
        Assert.Equal(1u, persisted.ClinicalEncryptionKeyVersion);
        Assert.Equal(fpB, persisted.ClinicalEncryptionKeyFingerprint);
    }

    [Fact]
    public async Task ResumeFromPlat05b_HandlesUncertainTimeoutRetryWithoutDuplication_AndStopsAtRealActivationBarrier()
    {
        var ct = TestContext.Current.CancellationToken;
        var dbConnectionString = await CreateMigratedDbAsync("full_flow", ct);
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 11, 29, 3, 0, 0, TimeSpan.Zero));
        var (tenantId, opId, requestId) = await RegisterTenantAsync(dbConnectionString, "clinica-plat05c-e2e", clock, ct);

        // Keep default retry budget intact (MaxAutomaticRetries=3 => MaxTotalAttempts=4).
        var defaultWorkerOptions = new ProvisioningWorkerOptions { Enabled = true };
        Assert.Equal(3, defaultWorkerOptions.MaxAutomaticRetries);
        Assert.Equal(4, defaultWorkerOptions.MaxTotalAttempts);

        // Prepare operation in PLAT-05B completed state (Infrastructure + ServiceDatabases CONFIRMED, stopped at ADAPTER_NOT_CONFIGURED).
        var infraRef = $"saas-tenant-databases/{CloudNativePgClusterSpec.BuildClusterName(tenantId)}@84fb9b6c-b40a-4c85-b822-810907498f73";
        await using (var seedDb = fixture.CreateDbContext(dbConnectionString))
        {
            var leaseStore = new ProvisioningLeaseStore(seedDb);
            var acquired = await leaseStore.TryAcquireNextAsync("worker-plat05b", clock.GetUtcNow(), TimeSpan.FromSeconds(60), 4, ct);
            Assert.NotNull(acquired);
            Assert.True(await leaseStore.TryRecordStageConfirmedAsync(acquired.Token, ProvisioningStage.InfrastructureInstance, infraRef, clock.GetUtcNow(), ct));
            Assert.True(await leaseStore.TryRecordStageConfirmedAsync(acquired.Token, ProvisioningStage.ServiceDatabases, null, clock.GetUtcNow(), ct));
            Assert.True(await leaseStore.TryReleaseWithRecoverableFailureAsync(
                acquired.Token,
                null,
                "ADAPTER_NOT_CONFIGURED",
                "Waiting for PLAT-05C adapters.",
                clock.GetUtcNow(),
                null,
                manualInterventionRequired: true,
                ct));
        }

        // Set up PLAT-05C stage executor with fake K8s Secret + scripted Clinical/Identity gRPC clients.
        var cnpgOptions = new CloudNativePgOptions
        {
            ServiceDatabases = new CloudNativePgServiceDatabasesOptions
            {
                Enabled = true,
                IdentityDistributionSecret = new ServiceDistributionSecretOptions { Namespace = "saas-vital", Name = "id-conn" },
                ClinicalDistributionSecret = new ServiceDistributionSecretOptions { Namespace = "saas-vital", Name = "cl-conn" }
            }
        };
        var backupDirPath = Path.Combine(Path.GetTempPath(), $"plat05c-h04-{Guid.NewGuid():N}");
        Directory.CreateDirectory(backupDirPath);
        try
        {
            var clinicalOptions = new ClinicalPreparationOptions
            {
                Enabled = true,
                GrpcAddress = "https://clinical-api.internal:8093",
                InternalServiceKey = "SyntheticClinicalInternalKey2026!",
                DeadlineSeconds = 60,
                BackupEvidenceDirectory = backupDirPath,
                EncryptionKeySecret = new ServiceDistributionSecretOptions { Namespace = "saas-vital", Name = "clinical-keys" }
            };
            var identityOptions = new IdentityPreparationOptions
            {
                Enabled = true,
                GrpcAddress = "https://identity-api.internal:8082",
                InternalServiceKey = "SyntheticIdentityInternalKey2026!",
                DeadlineSeconds = 5
            };

            var k8sSecretClient = new InMemoryClinicalKeySecretClient(clinicalOptions)
            {
                OnEntryReplaced = (entryKey, base64Key) =>
                {
                    if (entryKey == ClinicalEncryptionKeyFingerprint.BuildSecretEntryKey(tenantId, 1u)
                        && ClinicalEncryptionKeyFingerprint.TryDecodeCanonicalBase64Key(base64Key, out var rawKey))
                    {
                        var fp = ClinicalEncryptionKeyFingerprint.Compute(tenantId, 1u, rawKey);
                        var filePath = Path.Combine(backupDirPath, ClinicalKeyBackupEvidenceValidator.BuildEvidenceFileName(tenantId, 1u));
                        var json = System.Text.Json.JsonSerializer.Serialize(new
                        {
                            schemaVersion = 1,
                            tenantId = tenantId.ToString("D"),
                            operationId = opId.ToString("D"),
                            keyVersion = 1u,
                            keyFingerprint = Convert.ToHexStringLower(fp),
                            backupId = $"bkp-plat05c-{tenantId:N}",
                            encryptedArtifactSha256 = new string('b', 64),
                            restorationVerifiedAtUtc = "2026-11-29T12:00:00Z"
                        });
                        File.WriteAllText(filePath, json);
                    }
                }
            };
            var keyProvisioner = new ClinicalEncryptionKeyProvisioner(k8sSecretClient, NullLogger<ClinicalEncryptionKeyProvisioner>.Instance);
            var backupValidator = new ClinicalKeyBackupEvidenceValidator(clinicalOptions);

        var clinicalCalls = 0;
        var clinicalClient = new ScriptedClinicalGrpcClient(req =>
        {
            clinicalCalls++;
            if (clinicalCalls == 1)
            {
                // First call suffers uncertain deadline exceeded after key fingerprint & K8s Secret were already written.
                return GrpcProvisioningCallResult<EnsureClinicalTenantReadyResponse>.Failed(new ProvisioningStageResult(
                    ProvisioningStageOutcomeKind.UncertainTimeout,
                    "CLINICAL_TIMEOUT_UNCERTAIN",
                    "Clinical gRPC exceeded deadline."));
            }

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

        var expectedAdminId = Guid.Parse("77777777-8888-9999-aaaa-bbbbbbbbbbbb");
        var identityCalls = 0;
        var identityClient = new ScriptedIdentityGrpcClient(req =>
        {
            identityCalls++;
            return GrpcProvisioningCallResult<ProvisionInitialClinicAdminResponse>.Success(new ProvisionInitialClinicAdminResponse
            {
                TenantId = req.TenantId,
                ProvisioningRequestId = req.ProvisioningRequestId,
                InitialAdminAccountId = expectedAdminId.ToString("D"),
                Status = ProvisioningStatus.Ready,
                EvaluatedAtGmt6 = "2026-11-29T03:00:00-06:00",
                TemporaryPasswordEmailSent = true
            });
        });

        var clinicalHandler = new ClinicalPreparationStageHandler(keyProvisioner, backupValidator, clinicalClient, clinicalOptions, NullLogger<ClinicalPreparationStageHandler>.Instance);
        var identityHandler = new IdentityPreparationStageHandler(identityClient, NullLogger<IdentityPreparationStageHandler>.Instance);
        var executor = new CloudNativePgProvisioningStageExecutor(
            new UnusedClusterClient(),
            cnpgOptions,
            clock,
            NullLogger<CloudNativePgProvisioningStageExecutor>.Instance,
            serviceDatabasesHandler: null,
            clinicalHandler: clinicalHandler,
            identityHandler: identityHandler,
            clinicalOptions: clinicalOptions,
            identityOptions: identityOptions);

        // 1. Controlled resumption from PLAT-05B state
        await using (var resumeDb = fixture.CreateDbContext(dbConnectionString))
        {
            var resumeHandler = new ResumeProvisioningOperationHandler(
                new ProvisioningLeaseStore(resumeDb),
                executor,
                clock,
                defaultWorkerOptions,
                NullLogger<ResumeProvisioningOperationHandler>.Instance);

            var resumeResult = await resumeHandler.HandleAsync(opId, ct);
            Assert.True(resumeResult.Resumed);
            Assert.Equal(ProvisioningStage.ClinicalPreparation, resumeResult.NextStage);
        }

        // 2. Attempt 2: Clinical key generated & persisted, gRPC times out -> DeferredRetry + VERIFICATION_REQUIRED
        await using (var cycle2Db = fixture.CreateDbContext(dbConnectionString))
        {
            var processor = new ProvisioningOperationProcessor(
                new ProvisioningLeaseStore(cycle2Db),
                executor,
                clock,
                defaultWorkerOptions,
                NullLogger<ProvisioningOperationProcessor>.Instance);

            var cycle2 = await processor.ProcessNextAsync("worker-plat05c-1", ct);
            Assert.Equal(ProvisioningCycleOutcome.DeferredRetry, cycle2.Outcome);
            Assert.Equal(ProvisioningStage.ClinicalPreparation, cycle2.LastStage);
            Assert.Equal(2, cycle2.AttemptCount);
        }

        await using (var midVerifyDb = fixture.CreateDbContext(dbConnectionString))
        {
            var midOp = await midVerifyDb.TenantProvisioningOperations.SingleAsync(o => o.Id == opId, ct);
            Assert.Equal(ProvisioningStageState.VerificationRequired, midOp.ClinicalStageState);
            Assert.Equal(1u, midOp.ClinicalEncryptionKeyVersion);
            Assert.NotNull(midOp.ClinicalEncryptionKeyFingerprint);
            Assert.Equal(32, midOp.ClinicalEncryptionKeyFingerprint!.Length);
        }

        var originalKeyBase64 = k8sSecretClient.Data[ClinicalEncryptionKeyFingerprint.BuildSecretEntryKey(tenantId, 1u)];

        // 3. Advance clock past backoff -> Attempt 3 reuses existing key/fingerprint, confirms Clinical & Identity, parks at REAL_ACTIVATION_NOT_ENABLED
        clock.Advance(TimeSpan.FromMinutes(1));
        await using (var cycle3Db = fixture.CreateDbContext(dbConnectionString))
        {
            var processor = new ProvisioningOperationProcessor(
                new ProvisioningLeaseStore(cycle3Db),
                executor,
                clock,
                defaultWorkerOptions,
                NullLogger<ProvisioningOperationProcessor>.Instance);

            var cycle3 = await processor.ProcessNextAsync("worker-plat05c-2", ct);
            Assert.Equal(ProvisioningCycleOutcome.AwaitingRealActivation, cycle3.Outcome);
            Assert.Equal(ProvisioningStage.IdentityPreparation, cycle3.LastStage);
            Assert.Equal(3, cycle3.AttemptCount);
        }

        // Key was NOT regenerated or mutated on retry
        Assert.Equal(originalKeyBase64, k8sSecretClient.Data[ClinicalEncryptionKeyFingerprint.BuildSecretEntryKey(tenantId, 1u)]);
        Assert.Equal(1, k8sSecretClient.ReplaceCalls);
        Assert.Equal(2, clinicalCalls);
        Assert.Equal(1, identityCalls);

        await using var finalDb = fixture.CreateDbContext(dbConnectionString);
        var finalOp = await finalDb.TenantProvisioningOperations.SingleAsync(o => o.Id == opId, ct);
        var finalTenant = await finalDb.Tenants.SingleAsync(t => t.Id == tenantId, ct);

        Assert.Equal(ProvisioningStageState.Confirmed, finalOp.InfrastructureStageState);
        Assert.Equal(ProvisioningStageState.Confirmed, finalOp.ServiceDatabasesStageState);
        Assert.Equal(ProvisioningStageState.Confirmed, finalOp.ClinicalStageState);
        Assert.Equal(ProvisioningStageState.Confirmed, finalOp.IdentityStageState);
        Assert.Equal("20261129043333_InitialClinicalSchema", finalOp.ClinicalMigrationVersion);
        Assert.Equal(expectedAdminId.ToString("D"), finalOp.InitialAdminAccountId);
        Assert.Equal(1u, finalOp.ClinicalEncryptionKeyVersion);
        Assert.Equal(ProvisioningOperationStatus.FailedRetryable, finalOp.Status);
        Assert.Equal("REAL_ACTIVATION_NOT_ENABLED", finalOp.LastErrorCode);
        Assert.True(finalOp.ManualInterventionRequired);
        Assert.Null(finalOp.NextAttemptAtUtc);
        Assert.Equal(DomainTenantOperationalState.PendienteAdmin, finalTenant.OperationalState);
        Assert.False(finalTenant.CanAuthenticateAt(DateTimeOffset.UtcNow));

        // Verify resume-operation cannot bypass REAL_ACTIVATION_NOT_ENABLED when all 4 stages are Confirmed (PLAT-05D precondition).
        var secondResume = await new ResumeProvisioningOperationHandler(
            new ProvisioningLeaseStore(finalDb),
            executor,
            clock,
            defaultWorkerOptions,
            NullLogger<ResumeProvisioningOperationHandler>.Instance).HandleAsync(opId, ct);
        Assert.False(secondResume.Resumed);
        Assert.Equal(ResumeProvisioningOperationOutcome.AlreadyResumedOrNoPendingStage, secondResume.Outcome);
        }
        finally
        {
            if (Directory.Exists(backupDirPath))
            {
                Directory.Delete(backupDirPath, recursive: true);
            }
        }
    }

    [Fact]
    public async Task InterruptionAfterDurableFingerprintBeforeKubernetesSecretWrite_PreservesEvidenceAndStopsForRecoveryOnRetry()
    {
        var ct = TestContext.Current.CancellationToken;
        var dbConnectionString = await CreateMigratedDbAsync("crash_post_fp", ct);
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 11, 29, 4, 0, 0, TimeSpan.Zero));
        var (tenantId, opId, _) = await RegisterTenantAsync(dbConnectionString, "clinica-crash-fp", clock, ct);

        var infraRef = $"saas-tenant-databases/{CloudNativePgClusterSpec.BuildClusterName(tenantId)}@84fb9b6c-b40a-4c85-b822-810907498f73";
        await using (var seedDb = fixture.CreateDbContext(dbConnectionString))
        {
            var leaseStore = new ProvisioningLeaseStore(seedDb);
            var acquired = await leaseStore.TryAcquireNextAsync("worker-seed", clock.GetUtcNow(), TimeSpan.FromSeconds(60), 4, ct);
            Assert.NotNull(acquired);
            Assert.True(await leaseStore.TryRecordStageConfirmedAsync(acquired.Token, ProvisioningStage.InfrastructureInstance, infraRef, clock.GetUtcNow(), ct));
            Assert.True(await leaseStore.TryRecordStageConfirmedAsync(acquired.Token, ProvisioningStage.ServiceDatabases, null, clock.GetUtcNow(), ct));
            Assert.True(await leaseStore.TryReleaseWithRecoverableFailureAsync(
                acquired.Token,
                null,
                "ADAPTER_NOT_CONFIGURED",
                "Ready for PLAT-05C.",
                clock.GetUtcNow(),
                clock.GetUtcNow(),
                manualInterventionRequired: false,
                ct));
        }

        var clinicalOptions = new ClinicalPreparationOptions
        {
            Enabled = true,
            GrpcAddress = "https://clinical-api.internal:8093",
            InternalServiceKey = "SyntheticClinicalInternalKey2026!",
            DeadlineSeconds = 60,
            EncryptionKeySecret = new ServiceDistributionSecretOptions { Namespace = "saas-vital", Name = "clinical-keys" }
        };
        var k8sClient = new InMemoryClinicalKeySecretClient(clinicalOptions) { ThrowOnReplace = true };
        var keyProvisioner = new ClinicalEncryptionKeyProvisioner(k8sClient, NullLogger<ClinicalEncryptionKeyProvisioner>.Instance);
        var clinicalHandler = new ClinicalPreparationStageHandler(
            keyProvisioner,
            new ClinicalKeyBackupEvidenceValidator(clinicalOptions),
            new ScriptedClinicalGrpcClient(_ => throw new InvalidOperationException("gRPC must not be called when Secret write fails.")),
            clinicalOptions,
            NullLogger<ClinicalPreparationStageHandler>.Instance);

        var executor = new CloudNativePgProvisioningStageExecutor(
            new UnusedClusterClient(),
            new CloudNativePgOptions(),
            clock,
            NullLogger<CloudNativePgProvisioningStageExecutor>.Instance,
            clinicalHandler: clinicalHandler,
            clinicalOptions: clinicalOptions);

        var workerOptions = new ProvisioningWorkerOptions { Enabled = true, LeaseDurationSeconds = 30 };

        // Attempt 2 crashes after persisting fingerprint to PostgreSQL and before Secret write succeeds.
        await using (var crashDb = fixture.CreateDbContext(dbConnectionString))
        {
            var processor = new ProvisioningOperationProcessor(
                new ProvisioningLeaseStore(crashDb),
                executor,
                clock,
                workerOptions,
                NullLogger<ProvisioningOperationProcessor>.Instance);

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                processor.ProcessNextAsync("worker-crashed", ct));
        }

        await using (var verifyCrashDb = fixture.CreateDbContext(dbConnectionString))
        {
            var crashedOp = await verifyCrashDb.TenantProvisioningOperations.SingleAsync(o => o.Id == opId, ct);
            Assert.Equal(1u, crashedOp.ClinicalEncryptionKeyVersion);
            Assert.NotNull(crashedOp.ClinicalEncryptionKeyFingerprint);
            Assert.Empty(k8sClient.Data);
        }

        // After lease expires, recovery attempt sees durable fingerprint + absent Secret -> stops terminally for recovery (no silent regeneration).
        clock.Advance(TimeSpan.FromSeconds(45));
        k8sClient.ThrowOnReplace = false;
        await using (var recoveryDb = fixture.CreateDbContext(dbConnectionString))
        {
            var processor = new ProvisioningOperationProcessor(
                new ProvisioningLeaseStore(recoveryDb),
                executor,
                clock,
                workerOptions,
                NullLogger<ProvisioningOperationProcessor>.Instance);

            var recoveryCycle = await processor.ProcessNextAsync("worker-recovery", ct);
            Assert.Equal(ProvisioningCycleOutcome.TerminalFailed, recoveryCycle.Outcome);
        }

        await using var finalDb = fixture.CreateDbContext(dbConnectionString);
        var finalOp = await finalDb.TenantProvisioningOperations.SingleAsync(o => o.Id == opId, ct);
        Assert.Equal(ProvisioningOperationStatus.FailedTerminal, finalOp.Status);
        Assert.Equal("CLINICAL_KEY_RECOVERY_REQUIRED", finalOp.LastErrorCode);
        Assert.Equal(1u, finalOp.ClinicalEncryptionKeyVersion);
        Assert.NotNull(finalOp.ClinicalEncryptionKeyFingerprint);
    }

    private async Task<string> CreateMigratedDbAsync(string suffix, CancellationToken ct)
    {
        var connStr = await fixture.CreateEmptyDatabaseAsync($"plat05c_{suffix}_{Guid.NewGuid():N}", ct);
        await using var db = fixture.CreateDbContext(connStr);
        await db.Database.MigrateAsync(ct);
        return connStr;
    }

    private async Task<(Guid TenantId, Guid OperationId, string RequestId)> RegisterTenantAsync(
        string dbConnectionString,
        string publicId,
        TimeProvider clock,
        CancellationToken ct)
    {
        await using var db = fixture.CreateDbContext(dbConnectionString);
        var handler = new RegisterTenantHandler(db, clock, NullLogger<RegisterTenantHandler>.Instance);
        var result = await handler.HandleAsync(
            new RegisterTenantCommand(
                publicId,
                $"Clínica {publicId}",
                $"contacto@{publicId}.test",
                "Admin Inicial",
                $"admin@{publicId}.test",
                MaxActiveAccounts: 25),
            ct);
        Assert.Equal(RegisterTenantStatus.Created, result.Status);
        return (result.Tenant!.Id, result.Tenant.InitialProvisioning!.OperationId, result.Tenant.InitialProvisioning.ProvisioningRequestId);
    }

    private sealed class MutableTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset _utcNow = initialUtc;
        public override DateTimeOffset GetUtcNow() => _utcNow;
        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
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
        public bool ThrowOnReplace { get; set; }
        public Action<string, string>? OnEntryReplaced { get; set; }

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
            if (ThrowOnReplace)
            {
                throw new InvalidOperationException("Simulated crash before persisting Kubernetes Secret.");
            }

            ReplaceCalls++;
            _version++;
            Data.Clear();
            foreach (var entry in updatedData)
            {
                Data[entry.Key] = entry.Value;
                OnEntryReplaced?.Invoke(entry.Key, entry.Value);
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
}
