using System.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Saas.Platform.Api.Domain;
using Saas.Platform.Api.Persistence;

namespace Saas.Platform.Api.Features.Provisioning;

public enum ClinicalKeyEvidencePersistStatus
{
    Persisted = 0,
    LeaseLost = 1,
    AlreadyPresentConflict = 2
}

public sealed record ProvisioningLeaseToken(
    Guid OperationId,
    string LeaseOwner,
    long LeaseVersion);

public sealed record AcquiredProvisioningOperation(
    ProvisioningLeaseToken Token,
    Guid TenantId,
    string TenantPublicId,
    string TenantName,
    string ProvisioningRequestId,
    string InitialAdminFullName,
    string InitialAdminEmail,
    int AttemptCount,
    DateTimeOffset LeaseUntilUtc,
    ProvisioningStageState InfrastructureStageState,
    ProvisioningStageState ServiceDatabasesStageState,
    ProvisioningStageState ClinicalStageState,
    ProvisioningStageState IdentityStageState,
    string? InfrastructureResourceRef,
    string? ClinicalMigrationVersion,
    string? InitialAdminAccountId,
    uint? ClinicalEncryptionKeyVersion = null,
    byte[]? ClinicalEncryptionKeyFingerprint = null,
    bool HasCurrentServiceDatabaseEvidence = false)
{
    public AcquiredProvisioningOperation WithClinicalEncryptionKeyEvidence(uint keyVersion, byte[] fingerprint)
    {
        TenantProvisioningOperation.ValidateClinicalEncryptionKeyEvidence(keyVersion, fingerprint);
        return this with
        {
            ClinicalEncryptionKeyVersion = keyVersion,
            ClinicalEncryptionKeyFingerprint = [.. fingerprint]
        };
    }

    public ProvisioningStageState GetStageState(ProvisioningStage stage) => stage switch
    {
        ProvisioningStage.InfrastructureInstance => InfrastructureStageState,
        ProvisioningStage.ServiceDatabases => ServiceDatabasesStageState,
        ProvisioningStage.ClinicalPreparation => ClinicalStageState,
        ProvisioningStage.IdentityPreparation => IdentityStageState,
        _ => throw new ArgumentOutOfRangeException(nameof(stage), stage, "Unsupported provisioning stage.")
    };

    public AcquiredProvisioningOperation WithStageConfirmed(ProvisioningStage stage, string? technicalReference) =>
        stage switch
        {
            ProvisioningStage.InfrastructureInstance => this with
            {
                InfrastructureStageState = ProvisioningStageState.Confirmed,
                InfrastructureResourceRef = technicalReference ?? InfrastructureResourceRef
            },
            ProvisioningStage.ServiceDatabases => this with
            {
                ServiceDatabasesStageState = ProvisioningStageState.Confirmed,
                HasCurrentServiceDatabaseEvidence = HasCurrentServiceDatabaseEvidence ||
                    technicalReference == ServiceDatabasePreparationEvidence.CurrentRevision
            },
            ProvisioningStage.ClinicalPreparation => this with
            {
                ClinicalStageState = ProvisioningStageState.Confirmed,
                ClinicalMigrationVersion = technicalReference ?? ClinicalMigrationVersion
            },
            ProvisioningStage.IdentityPreparation => this with
            {
                IdentityStageState = ProvisioningStageState.Confirmed,
                InitialAdminAccountId = technicalReference ?? InitialAdminAccountId
            },
            _ => throw new ArgumentOutOfRangeException(nameof(stage), stage, "Unsupported provisioning stage.")
        };
}

public enum ResumeProvisioningOperationOutcome
{
    Resumed = 0,
    NotFound = 1,
    TenantNotPendingAdmin = 2,
    InvalidStatusOrReason = 3,
    AlreadyResumedOrNoPendingStage = 4,
    ActiveLease = 5,
    AttemptBudgetExhausted = 6,
    NextStageAdapterNotConfigured = 7,
    ActivationPrerequisitesUnmet = 8,
    ClinicalKeyBackupEvidenceRequired = 9
}

public sealed record ResumeProvisioningOperationResult(
    ResumeProvisioningOperationOutcome Outcome,
    Guid OperationId,
    Guid? TenantId = null,
    ProvisioningStage? NextStage = null,
    int? AttemptCount = null,
    string? Summary = null)
{
    public bool Resumed => Outcome == ResumeProvisioningOperationOutcome.Resumed;
}

/// <summary>
/// Almacén atómico de arrendamientos (lease + fencing) y progreso durable sobre PostgreSQL.
/// Todas las transacciones y bloqueos de fila se liberan inmediatamente antes de invocar adaptadores externos.
/// </summary>
public sealed class ProvisioningLeaseStore(PlatformDbContext dbContext)
{
    private readonly string _connectionString = dbContext.Database.GetConnectionString()
        ?? throw new InvalidOperationException("PlatformDatabase connection string is not configured.");

    public async Task<int> MarkExpiredExhaustedLeasesAsync(
        DateTimeOffset utcNow,
        int maxTotalAttempts,
        CancellationToken cancellationToken)
    {
        const string sql = """
            UPDATE platform.tenant_provisioning_operations
            SET status = 'FAILED_RETRYABLE',
                lease_owner = NULL,
                lease_until_utc = NULL,
                next_attempt_at_utc = NULL,
                manual_intervention_required = TRUE,
                infrastructure_stage_state = CASE
                    WHEN infrastructure_stage_state = 'PENDING' THEN 'VERIFICATION_REQUIRED'
                    ELSE infrastructure_stage_state
                END,
                service_databases_stage_state = CASE
                    WHEN infrastructure_stage_state = 'CONFIRMED' AND service_databases_stage_state = 'PENDING' THEN 'VERIFICATION_REQUIRED'
                    ELSE service_databases_stage_state
                END,
                clinical_stage_state = CASE
                    WHEN infrastructure_stage_state = 'CONFIRMED' AND service_databases_stage_state = 'CONFIRMED' AND clinical_stage_state = 'PENDING' THEN 'VERIFICATION_REQUIRED'
                    ELSE clinical_stage_state
                END,
                identity_stage_state = CASE
                    WHEN infrastructure_stage_state = 'CONFIRMED' AND service_databases_stage_state = 'CONFIRMED' AND clinical_stage_state = 'CONFIRMED' AND identity_stage_state = 'PENDING' THEN 'VERIFICATION_REQUIRED'
                    ELSE identity_stage_state
                END,
                last_error_code = 'RETRIES_EXHAUSTED_LEASE_EXPIRED',
                last_error_summary = 'Provisioning lease expired after reaching the maximum configured attempts; manual intervention is required.',
                updated_at_utc = @utcNow,
                concurrency_stamp = @concurrencyStamp
            WHERE status = 'IN_PROGRESS'
              AND lease_until_utc <= @utcNow
              AND attempt_count >= @maxTotalAttempts;
            """;

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("utcNow", utcNow.ToUniversalTime());
        command.Parameters.AddWithValue("maxTotalAttempts", maxTotalAttempts);
        command.Parameters.AddWithValue("concurrencyStamp", Guid.NewGuid());

        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<AcquiredProvisioningOperation?> TryAcquireNextAsync(
        string workerId,
        DateTimeOffset utcNow,
        TimeSpan leaseDuration,
        int maxTotalAttempts,
        CancellationToken cancellationToken)
    {
        var normalizedWorkerId = ValidateWorkerId(workerId);
        if (leaseDuration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(leaseDuration), "Lease duration must be positive.");
        }

        var nowUtc = utcNow.ToUniversalTime();
        var leaseUntilUtc = nowUtc.Add(leaseDuration);

        const string acquireSql = """
            WITH candidate AS (
                SELECT op.id
                FROM platform.tenant_provisioning_operations AS op
                INNER JOIN platform.tenants AS t ON t.id = op.tenant_id
                WHERE t.operational_state = 'PENDIENTE_ADMIN'
                  AND op.attempt_count < @maxTotalAttempts
                  AND (
                      op.status = 'PENDING'
                      OR (op.status = 'FAILED_RETRYABLE'
                          AND op.manual_intervention_required = FALSE
                          AND (op.next_attempt_at_utc IS NULL OR op.next_attempt_at_utc <= @utcNow))
                      OR (op.status = 'IN_PROGRESS'
                          AND op.lease_until_utc <= @utcNow)
                  )
                ORDER BY op.created_at_utc ASC, op.id ASC
                FOR UPDATE OF op SKIP LOCKED
                LIMIT 1
            )
            UPDATE platform.tenant_provisioning_operations AS target
            SET status = 'IN_PROGRESS',
                lease_owner = @workerId,
                lease_until_utc = @leaseUntilUtc,
                lease_version = target.lease_version + 1,
                attempt_count = target.attempt_count + 1,
                last_attempt_at_utc = @utcNow,
                next_attempt_at_utc = NULL,
                infrastructure_stage_state = CASE
                    WHEN target.status = 'IN_PROGRESS' AND target.infrastructure_stage_state = 'PENDING' THEN 'VERIFICATION_REQUIRED'
                    ELSE target.infrastructure_stage_state
                END,
                service_databases_stage_state = CASE
                    WHEN target.status = 'IN_PROGRESS' AND target.infrastructure_stage_state = 'CONFIRMED' AND target.service_databases_stage_state = 'PENDING' THEN 'VERIFICATION_REQUIRED'
                    ELSE target.service_databases_stage_state
                END,
                clinical_stage_state = CASE
                    WHEN target.status = 'IN_PROGRESS' AND target.infrastructure_stage_state = 'CONFIRMED' AND target.service_databases_stage_state = 'CONFIRMED' AND target.clinical_stage_state = 'PENDING' THEN 'VERIFICATION_REQUIRED'
                    ELSE target.clinical_stage_state
                END,
                identity_stage_state = CASE
                    WHEN target.status = 'IN_PROGRESS' AND target.infrastructure_stage_state = 'CONFIRMED' AND target.service_databases_stage_state = 'CONFIRMED' AND target.clinical_stage_state = 'CONFIRMED' AND target.identity_stage_state = 'PENDING' THEN 'VERIFICATION_REQUIRED'
                    ELSE target.identity_stage_state
                END,
                updated_at_utc = @utcNow,
                concurrency_stamp = @concurrencyStamp
            FROM candidate
            WHERE target.id = candidate.id
            RETURNING target.id;
            """;

        const string loadSql = """
            SELECT
                op.id,
                op.lease_owner,
                op.lease_version,
                op.tenant_id,
                t.public_id,
                t.name,
                op.provisioning_request_id,
                op.initial_admin_full_name,
                op.initial_admin_email,
                op.attempt_count,
                op.lease_until_utc,
                op.infrastructure_stage_state,
                op.service_databases_stage_state,
                op.clinical_stage_state,
                op.identity_stage_state,
                op.infrastructure_resource_ref,
                op.clinical_migration_version,
                op.initial_admin_account_id,
                op.clinical_encryption_key_version,
                op.clinical_encryption_key_fingerprint,
                EXISTS (SELECT 1 FROM platform.service_database_preparation_evidence AS evidence
                        WHERE evidence.operation_id = op.id AND evidence.revision = @preparationRevision)
            FROM platform.tenant_provisioning_operations AS op
            INNER JOIN platform.tenants AS t ON t.id = op.tenant_id
            WHERE op.id = @operationId;
            """;

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        Guid? acquiredId;
        await using (var acquireCommand = new NpgsqlCommand(acquireSql, connection, transaction))
        {
            acquireCommand.Parameters.AddWithValue("workerId", normalizedWorkerId);
            acquireCommand.Parameters.AddWithValue("utcNow", nowUtc);
            acquireCommand.Parameters.AddWithValue("leaseUntilUtc", leaseUntilUtc);
            acquireCommand.Parameters.AddWithValue("maxTotalAttempts", maxTotalAttempts);
            acquireCommand.Parameters.AddWithValue("concurrencyStamp", Guid.NewGuid());

            var scalar = await acquireCommand.ExecuteScalarAsync(cancellationToken);
            acquiredId = scalar is Guid id ? id : null;
        }

        if (acquiredId is null)
        {
            await transaction.CommitAsync(cancellationToken);
            return null;
        }

        AcquiredProvisioningOperation? acquired = null;
        await using (var loadCommand = new NpgsqlCommand(loadSql, connection, transaction))
        {
            loadCommand.Parameters.AddWithValue("operationId", acquiredId.Value);
            loadCommand.Parameters.AddWithValue("preparationRevision", ServiceDatabasePreparationEvidence.CurrentRevision);

            await using var reader = await loadCommand.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                var token = new ProvisioningLeaseToken(
                    reader.GetGuid(0),
                    reader.GetString(1),
                    reader.GetInt64(2));

                acquired = new AcquiredProvisioningOperation(
                    Token: token,
                    TenantId: reader.GetGuid(3),
                    TenantPublicId: reader.GetString(4),
                    TenantName: reader.GetString(5),
                    ProvisioningRequestId: reader.GetString(6),
                    InitialAdminFullName: reader.GetString(7),
                    InitialAdminEmail: reader.GetString(8),
                    AttemptCount: reader.GetInt32(9),
                    LeaseUntilUtc: reader.GetFieldValue<DateTimeOffset>(10),
                    InfrastructureStageState: ProvisioningStageStateExtensions.ParseCode(reader.GetString(11)),
                    ServiceDatabasesStageState: ProvisioningStageStateExtensions.ParseCode(reader.GetString(12)),
                    ClinicalStageState: ProvisioningStageStateExtensions.ParseCode(reader.GetString(13)),
                    IdentityStageState: ProvisioningStageStateExtensions.ParseCode(reader.GetString(14)),
                    InfrastructureResourceRef: reader.IsDBNull(15) ? null : reader.GetString(15),
                    ClinicalMigrationVersion: reader.IsDBNull(16) ? null : reader.GetString(16),
                    InitialAdminAccountId: reader.IsDBNull(17) ? null : reader.GetString(17),
                    ClinicalEncryptionKeyVersion: reader.IsDBNull(18) ? null : checked((uint)reader.GetInt64(18)),
                    ClinicalEncryptionKeyFingerprint: reader.IsDBNull(19) ? null : reader.GetFieldValue<byte[]>(19),
                    HasCurrentServiceDatabaseEvidence: reader.GetBoolean(20));
            }
        }

        await transaction.CommitAsync(cancellationToken);
        return acquired;
    }

    public async Task<bool> TryRenewLeaseAsync(
        ProvisioningLeaseToken token,
        DateTimeOffset utcNow,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(token);
        if (leaseDuration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(leaseDuration), "Lease duration must be positive.");
        }

        var nowUtc = utcNow.ToUniversalTime();
        var newLeaseUntilUtc = nowUtc.Add(leaseDuration);

        const string sql = """
            UPDATE platform.tenant_provisioning_operations
            SET lease_until_utc = @newLeaseUntilUtc,
                updated_at_utc = @utcNow,
                concurrency_stamp = @concurrencyStamp
            WHERE id = @id
              AND status = 'IN_PROGRESS'
              AND lease_owner = @leaseOwner
              AND lease_version = @leaseVersion
              AND lease_until_utc > @utcNow;
            """;

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        await using var command = new NpgsqlCommand(sql, connection);
        AddFenceParameters(command, token, nowUtc);
        command.Parameters.AddWithValue("newLeaseUntilUtc", newLeaseUntilUtc);

        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<bool> TryRecordStageConfirmedAsync(
        ProvisioningLeaseToken token,
        ProvisioningStage stage,
        string? technicalReference,
        DateTimeOffset utcNow,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(token);
        var sanitizedRef = TenantProvisioningOperation.SanitizeTechnicalReference(technicalReference);
        var nowUtc = utcNow.ToUniversalTime();

        var stageColumn = GetStageColumnName(stage);
        var refColumn = GetTechnicalReferenceColumnName(stage);

        var refAssignment = refColumn is not null && sanitizedRef is not null
            ? $", {refColumn} = @technicalReference"
            : string.Empty;

        var sql = $"""
            UPDATE platform.tenant_provisioning_operations
            SET {stageColumn} = 'CONFIRMED'{refAssignment},
                updated_at_utc = @utcNow,
                concurrency_stamp = @concurrencyStamp
            WHERE id = @id
              AND status = 'IN_PROGRESS'
              AND lease_owner = @leaseOwner
              AND lease_version = @leaseVersion
              AND lease_until_utc > @utcNow;
            """;

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        var recordsCurrentEvidence = stage == ProvisioningStage.ServiceDatabases &&
            sanitizedRef == ServiceDatabasePreparationEvidence.CurrentRevision;
        if (recordsCurrentEvidence)
        {
            sql = $"""
                WITH confirmed AS ({sql.TrimEnd().TrimEnd(';')} RETURNING id)
                INSERT INTO platform.service_database_preparation_evidence (operation_id, revision, confirmed_at_utc)
                SELECT id, @preparationRevision, @utcNow FROM confirmed
                ON CONFLICT (operation_id, revision) DO UPDATE
                SET confirmed_at_utc = EXCLUDED.confirmed_at_utc;
                """;
        }

        await using var command = new NpgsqlCommand(sql, connection);
        AddFenceParameters(command, token, nowUtc);
        if (recordsCurrentEvidence)
        {
            command.Parameters.AddWithValue("preparationRevision", ServiceDatabasePreparationEvidence.CurrentRevision);
        }
        if (refColumn is not null && sanitizedRef is not null)
        {
            command.Parameters.AddWithValue("technicalReference", sanitizedRef);
        }

        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<ClinicalKeyEvidencePersistStatus> TryPersistClinicalEncryptionKeyEvidenceAsync(
        ProvisioningLeaseToken token,
        uint keyVersion,
        ReadOnlyMemory<byte> fingerprint,
        DateTimeOffset utcNow,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(token);
        TenantProvisioningOperation.ValidateClinicalEncryptionKeyEvidence(keyVersion, fingerprint.Span);

        var nowUtc = utcNow.ToUniversalTime();
        var fingerprintBytes = fingerprint.ToArray();

        const string updateSql = """
            UPDATE platform.tenant_provisioning_operations
            SET clinical_encryption_key_version = @keyVersion,
                clinical_encryption_key_fingerprint = @fingerprint,
                updated_at_utc = @utcNow,
                concurrency_stamp = @concurrencyStamp
            WHERE id = @id
              AND status = 'IN_PROGRESS'
              AND lease_owner = @leaseOwner
              AND lease_version = @leaseVersion
              AND lease_until_utc > @utcNow
              AND clinical_encryption_key_version IS NULL
              AND clinical_encryption_key_fingerprint IS NULL;
            """;

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        await using (var updateCommand = new NpgsqlCommand(updateSql, connection))
        {
            AddFenceParameters(updateCommand, token, nowUtc);
            updateCommand.Parameters.AddWithValue("keyVersion", checked((long)keyVersion));
            updateCommand.Parameters.AddWithValue("fingerprint", fingerprintBytes);

            if (await updateCommand.ExecuteNonQueryAsync(cancellationToken) == 1)
            {
                return ClinicalKeyEvidencePersistStatus.Persisted;
            }
        }

        const string inspectSql = """
            SELECT clinical_encryption_key_version IS NOT NULL OR clinical_encryption_key_fingerprint IS NOT NULL
            FROM platform.tenant_provisioning_operations
            WHERE id = @id
              AND status = 'IN_PROGRESS'
              AND lease_owner = @leaseOwner
              AND lease_version = @leaseVersion
              AND lease_until_utc > @utcNow;
            """;

        await using var inspectCommand = new NpgsqlCommand(inspectSql, connection);
        inspectCommand.Parameters.AddWithValue("id", token.OperationId);
        inspectCommand.Parameters.AddWithValue("leaseOwner", token.LeaseOwner);
        inspectCommand.Parameters.AddWithValue("leaseVersion", token.LeaseVersion);
        inspectCommand.Parameters.AddWithValue("utcNow", nowUtc);

        var hasActiveFence = await inspectCommand.ExecuteScalarAsync(cancellationToken);
        return hasActiveFence is bool
            ? ClinicalKeyEvidencePersistStatus.AlreadyPresentConflict
            : ClinicalKeyEvidencePersistStatus.LeaseLost;
    }

    public async Task<bool> IsLeaseStillValidAsync(
        ProvisioningLeaseToken token,
        DateTimeOffset utcNow,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(token);

        const string sql = """
            SELECT 1
            FROM platform.tenant_provisioning_operations
            WHERE id = @id
              AND status = 'IN_PROGRESS'
              AND lease_owner = @leaseOwner
              AND lease_version = @leaseVersion
              AND lease_until_utc > @utcNow;
            """;

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", token.OperationId);
        command.Parameters.AddWithValue("leaseOwner", token.LeaseOwner);
        command.Parameters.AddWithValue("leaseVersion", token.LeaseVersion);
        command.Parameters.AddWithValue("utcNow", utcNow.ToUniversalTime());

        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }

    public async Task<bool> TryReleaseWithRecoverableFailureAsync(
        ProvisioningLeaseToken token,
        ProvisioningStage? markStageVerificationRequired,
        string errorCode,
        string errorSummary,
        DateTimeOffset utcNow,
        DateTimeOffset? nextAttemptAtUtc,
        bool manualInterventionRequired,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(token);

        var normalizedCode = TenantProvisioningOperation.NormalizeErrorCode(errorCode);
        var sanitizedSummary = TenantProvisioningOperation.SanitizeDiagnosticSummary(errorSummary);
        var nowUtc = utcNow.ToUniversalTime();

        var stageAssignment = markStageVerificationRequired is { } stage
            ? $", {GetStageColumnName(stage)} = 'VERIFICATION_REQUIRED'"
            : string.Empty;

        var sql = $"""
            UPDATE platform.tenant_provisioning_operations
            SET status = 'FAILED_RETRYABLE',
                lease_owner = NULL,
                lease_until_utc = NULL,
                next_attempt_at_utc = @nextAttemptAtUtc,
                manual_intervention_required = @manualInterventionRequired,
                last_error_code = @errorCode,
                last_error_summary = @errorSummary{stageAssignment},
                updated_at_utc = @utcNow,
                concurrency_stamp = @concurrencyStamp
            WHERE id = @id
              AND status = 'IN_PROGRESS'
              AND lease_owner = @leaseOwner
              AND lease_version = @leaseVersion
              AND lease_until_utc > @utcNow;
            """;

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        await using var command = new NpgsqlCommand(sql, connection);
        AddFenceParameters(command, token, nowUtc);
        command.Parameters.AddWithValue(
            "nextAttemptAtUtc",
            nextAttemptAtUtc.HasValue ? nextAttemptAtUtc.Value.ToUniversalTime() : DBNull.Value);
        command.Parameters.AddWithValue("manualInterventionRequired", manualInterventionRequired);
        command.Parameters.AddWithValue("errorCode", normalizedCode);
        command.Parameters.AddWithValue("errorSummary", sanitizedSummary);

        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<bool> TryReleaseWithTerminalFailureAsync(
        ProvisioningLeaseToken token,
        string errorCode,
        string errorSummary,
        DateTimeOffset utcNow,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(token);

        var normalizedCode = TenantProvisioningOperation.NormalizeErrorCode(errorCode);
        var sanitizedSummary = TenantProvisioningOperation.SanitizeDiagnosticSummary(errorSummary);
        var nowUtc = utcNow.ToUniversalTime();

        const string sql = """
            UPDATE platform.tenant_provisioning_operations
            SET status = 'FAILED_TERMINAL',
                lease_owner = NULL,
                lease_until_utc = NULL,
                next_attempt_at_utc = NULL,
                manual_intervention_required = TRUE,
                last_error_code = @errorCode,
                last_error_summary = @errorSummary,
                updated_at_utc = @utcNow,
                concurrency_stamp = @concurrencyStamp
            WHERE id = @id
              AND status = 'IN_PROGRESS'
              AND lease_owner = @leaseOwner
              AND lease_version = @leaseVersion
              AND lease_until_utc > @utcNow;
            """;

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        await using var command = new NpgsqlCommand(sql, connection);
        AddFenceParameters(command, token, nowUtc);
        command.Parameters.AddWithValue("errorCode", normalizedCode);
        command.Parameters.AddWithValue("errorSummary", sanitizedSummary);

        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    private static readonly TimeSpan DefaultUncertainCommitReconciliationLockTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan DefaultUncertainCommitReconciliationTimeout = TimeSpan.FromSeconds(5);

    public Task<TenantActivationResult> TryCompleteAndActivateTenantAsync(
        ProvisioningLeaseToken token,
        Guid expectedTenantId,
        TimeProvider timeProvider,
        bool realProvisioningAdaptersUsed,
        bool realActivationEnabled,
        CancellationToken cancellationToken,
        bool requireCurrentServiceDatabaseEvidence = false) =>
        TryCompleteAndActivateTenantAsync(
            token,
            expectedTenantId,
            timeProvider,
            realProvisioningAdaptersUsed,
            realActivationEnabled,
            cancellationToken,
            beforeCommitHook: null,
            commitOverride: null,
            reconciliationConnectionStringOverride: null,
            reconciliationLockTimeoutOverride: null,
            requireCurrentServiceDatabaseEvidence: requireCurrentServiceDatabaseEvidence);

    internal async Task<TenantActivationResult> TryCompleteAndActivateTenantAsync(
        ProvisioningLeaseToken token,
        Guid expectedTenantId,
        TimeProvider timeProvider,
        bool realProvisioningAdaptersUsed,
        bool realActivationEnabled,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task>? beforeCommitHook,
        Func<NpgsqlTransaction, CancellationToken, Task>? commitOverride = null,
        string? reconciliationConnectionStringOverride = null,
        TimeSpan? reconciliationLockTimeoutOverride = null,
        bool requireCurrentServiceDatabaseEvidence = false)
    {
        ArgumentNullException.ThrowIfNull(token);
        ArgumentNullException.ThrowIfNull(timeProvider);

        NpgsqlConnection? connection = null;
        NpgsqlTransaction? transaction = null;
        var committedOrHandedOff = false;

        try
        {
            connection = new NpgsqlConnection(_connectionString);
            await connection.OpenAsync(cancellationToken);
            transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);

            // Orden determinístico de bloqueos (operation -> tenant) para prevenir deadlocks.
            var opRow = await LockOperationForActivationAsync(connection, transaction, token.OperationId, cancellationToken);
            if (opRow is null)
            {
                await SafeRollbackAsync(transaction);
                return TenantActivationResult.IncompatibleState(
                    "OPERATION_NOT_FOUND",
                    "Provisioning operation was not found during final activation.");
            }

            if (opRow.TenantId != expectedTenantId)
            {
                await SafeRollbackAsync(transaction);
                return TenantActivationResult.IncompatibleState(
                    "TENANT_OPERATION_MISMATCH",
                    "Provisioning operation does not belong to the expected tenant.");
            }

            var tenantRow = await LockTenantForActivationAsync(connection, transaction, opRow.TenantId, cancellationToken);
            if (tenantRow is null)
            {
                await SafeRollbackAsync(transaction);
                return TenantActivationResult.IncompatibleState(
                    "TENANT_NOT_FOUND",
                    "Tenant record was not found during final activation.");
            }

            // A-01: Evaluar la vigencia efectiva del lease DESPUÉS de adquirir ambos bloqueos.
            var effectiveUtcNow = timeProvider.GetUtcNow().ToUniversalTime();

            var validationOutcome = EvaluateActivationLockState(
                opRow,
                tenantRow,
                token,
                effectiveUtcNow,
                realProvisioningAdaptersUsed,
                realActivationEnabled,
                requireCurrentServiceDatabaseEvidence);

            if (validationOutcome is not null)
            {
                await SafeRollbackAsync(transaction);
                return validationOutcome;
            }

            var tenantActivated = await UpdateTenantActiveAsync(
                connection,
                transaction,
                tenantRow.TenantId,
                effectiveUtcNow,
                cancellationToken);

            if (!tenantActivated)
            {
                await SafeRollbackAsync(transaction);
                return TenantActivationResult.IncompatibleState(
                    "TENANT_ACTIVATION_CONDITION_FAILED",
                    "Tenant row could not transition atomically from PENDIENTE_ADMIN to ACTIVA.");
            }

            // Re-verificar la vigencia temporal justo antes de confirmar la operación cercada.
            var postTenantUpdateUtcNow = timeProvider.GetUtcNow().ToUniversalTime();
            var finalLeaseCheckUtcNow = postTenantUpdateUtcNow > effectiveUtcNow
                ? postTenantUpdateUtcNow
                : effectiveUtcNow;

            var operationCompleted = await UpdateOperationCompletedAsync(
                connection,
                transaction,
                token,
                tenantRow.TenantId,
                effectiveUtcNow,
                finalLeaseCheckUtcNow,
                cancellationToken);

            if (!operationCompleted)
            {
                await SafeRollbackAsync(transaction);
                return TenantActivationResult.LeaseLost();
            }

            if (beforeCommitHook is not null)
            {
                await beforeCommitHook(cancellationToken);
            }

            committedOrHandedOff = true;
            return await CommitActivationTransactionAsync(
                connection,
                transaction,
                token.OperationId,
                expectedTenantId,
                effectiveUtcNow,
                commitOverride,
                reconciliationConnectionStringOverride,
                reconciliationLockTimeoutOverride,
                cancellationToken);
        }
        catch (OperationCanceledException) when (!committedOrHandedOff)
        {
            await SafeRollbackAsync(transaction);
            throw;
        }
        catch (PostgresException ex) when (!committedOrHandedOff && IsTransientPostgresFailure(ex))
        {
            await SafeRollbackAsync(transaction);
            return TenantActivationResult.TransientFailure(
                "ACTIVATION_TRANSIENT_FAILURE",
                $"Transient PostgreSQL conflict ({ex.SqlState}) during tenant activation; safe to retry.");
        }
        catch (PostgresException ex) when (!committedOrHandedOff)
        {
            await SafeRollbackAsync(transaction);
            return TenantActivationResult.IncompatibleState(
                "ACTIVATION_DB_CONSTRAINT_CONFLICT",
                $"PostgreSQL rejected tenant activation ({ex.SqlState}).");
        }
        catch (NpgsqlException) when (!committedOrHandedOff)
        {
            await SafeRollbackAsync(transaction);
            return TenantActivationResult.TransientFailure(
                "ACTIVATION_TRANSIENT_FAILURE",
                "PostgreSQL connection error before committing tenant activation; safe to retry.");
        }
        catch (TimeoutException) when (!committedOrHandedOff)
        {
            await SafeRollbackAsync(transaction);
            return TenantActivationResult.TransientFailure(
                "ACTIVATION_TRANSIENT_FAILURE",
                "Database timeout before committing tenant activation; safe to retry.");
        }
        catch (IOException) when (!committedOrHandedOff)
        {
            await SafeRollbackAsync(transaction);
            return TenantActivationResult.TransientFailure(
                "ACTIVATION_TRANSIENT_FAILURE",
                "I/O failure before committing tenant activation; safe to retry.");
        }
        finally
        {
            if (!committedOrHandedOff)
            {
                await SafeRollbackAsync(transaction);
                await SafeDisposeAsync(transaction, connection);
            }
        }
    }

    private async Task<TenantActivationResult> CommitActivationTransactionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid operationId,
        Guid expectedTenantId,
        DateTimeOffset effectiveUtcNow,
        Func<NpgsqlTransaction, CancellationToken, Task>? commitOverride,
        string? reconciliationConnectionStringOverride,
        TimeSpan? reconciliationLockTimeoutOverride,
        CancellationToken cancellationToken)
    {
        try
        {
            if (commitOverride is not null)
            {
                await commitOverride(transaction, cancellationToken);
            }
            else
            {
                await transaction.CommitAsync(cancellationToken);
            }

            await SafeDisposeAsync(transaction, connection);
            return TenantActivationResult.Activated(effectiveUtcNow);
        }
        catch (OperationCanceledException)
        {
            // No asumir rollback automáticamente si la cancelación ocurrió durante CommitAsync.
            await SafeDisposeAsync(transaction, connection);
            return await ReconcileAfterUncertainCommitAsync(
                operationId,
                expectedTenantId,
                reconciliationConnectionStringOverride,
                reconciliationLockTimeoutOverride,
                cancelledDuringCommit: true);
        }
        catch (PostgresException ex) when (IsTransientPostgresFailure(ex))
        {
            await SafeRollbackAsync(transaction);
            await SafeDisposeAsync(transaction, connection);
            return await ReconcileAfterUncertainCommitAsync(
                operationId,
                expectedTenantId,
                reconciliationConnectionStringOverride,
                reconciliationLockTimeoutOverride,
                cancelledDuringCommit: false);
        }
        catch (PostgresException ex)
        {
            await SafeRollbackAsync(transaction);
            await SafeDisposeAsync(transaction, connection);
            return TenantActivationResult.IncompatibleState(
                "ACTIVATION_DB_CONSTRAINT_CONFLICT",
                $"PostgreSQL rejected commit of tenant activation ({ex.SqlState}).");
        }
        catch (NpgsqlException)
        {
            await SafeDisposeAsync(transaction, connection);
            return await ReconcileAfterUncertainCommitAsync(
                operationId,
                expectedTenantId,
                reconciliationConnectionStringOverride,
                reconciliationLockTimeoutOverride,
                cancelledDuringCommit: false);
        }
        catch (TimeoutException)
        {
            await SafeDisposeAsync(transaction, connection);
            return await ReconcileAfterUncertainCommitAsync(
                operationId,
                expectedTenantId,
                reconciliationConnectionStringOverride,
                reconciliationLockTimeoutOverride,
                cancelledDuringCommit: false);
        }
        catch (IOException)
        {
            await SafeDisposeAsync(transaction, connection);
            return await ReconcileAfterUncertainCommitAsync(
                operationId,
                expectedTenantId,
                reconciliationConnectionStringOverride,
                reconciliationLockTimeoutOverride,
                cancelledDuringCommit: false);
        }
        catch
        {
            await SafeRollbackAsync(transaction);
            await SafeDisposeAsync(transaction, connection);
            throw;
        }
    }

    private async Task<TenantActivationResult> ReconcileAfterUncertainCommitAsync(
        Guid operationId,
        Guid expectedTenantId,
        string? connectionStringOverride,
        TimeSpan? lockTimeoutOverride,
        bool cancelledDuringCommit)
    {
        using var reconcileCts = new CancellationTokenSource(DefaultUncertainCommitReconciliationTimeout);
        var reconciled = await InspectActivationOutcomeAfterUncertainCommitAsync(
            operationId,
            expectedTenantId,
            lockTimeoutOverride ?? DefaultUncertainCommitReconciliationLockTimeout,
            connectionStringOverride,
            reconcileCts.Token);

        if (cancelledDuringCommit
            && reconciled.Status == TenantActivationStatus.UncertainCommit)
        {
            return TenantActivationResult.UncertainCommit(
                "ACTIVATION_COMMIT_CANCELLED_UNCERTAIN",
                "Activation commit was cancelled and outcome could not be determined immediately; verification retry scheduled without duplicating stages.");
        }

        return reconciled;
    }

    internal Task<TenantActivationResult> InspectActivationOutcomeAfterUncertainCommitAsync(
        Guid operationId,
        Guid expectedTenantId,
        CancellationToken cancellationToken) =>
        InspectActivationOutcomeAfterUncertainCommitAsync(
            operationId,
            expectedTenantId,
            DefaultUncertainCommitReconciliationLockTimeout,
            connectionStringOverride: null,
            cancellationToken);

    internal async Task<TenantActivationResult> InspectActivationOutcomeAfterUncertainCommitAsync(
        Guid operationId,
        Guid expectedTenantId,
        TimeSpan lockTimeout,
        string? connectionStringOverride,
        CancellationToken cancellationToken)
    {
        var effectiveConnectionString = connectionStringOverride ?? _connectionString;
        var lockTimeoutMs = Math.Clamp((int)Math.Ceiling(lockTimeout.TotalMilliseconds), 50, 10_000);

        const string inspectSql = """
            SELECT op.tenant_id,
                   op.status,
                   op.completed_at_utc,
                   t.operational_state
            FROM platform.tenant_provisioning_operations AS op
            INNER JOIN platform.tenants AS t ON t.id = op.tenant_id
            WHERE op.id = @operationId
            FOR SHARE OF op, t;
            """;

        try
        {
            await using var freshConnection = new NpgsqlConnection(effectiveConnectionString);
            await freshConnection.OpenAsync(cancellationToken);
            await using var transaction = await freshConnection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);

            await using (var lockTimeoutCommand = new NpgsqlCommand($"SET LOCAL lock_timeout = '{lockTimeoutMs}ms';", freshConnection, transaction))
            {
                await lockTimeoutCommand.ExecuteNonQueryAsync(cancellationToken);
            }

            await using var command = new NpgsqlCommand(inspectSql, freshConnection, transaction);
            command.Parameters.AddWithValue("operationId", operationId);

            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                await SafeRollbackAsync(transaction);
                return TenantActivationResult.IncompatibleState(
                    "OPERATION_NOT_FOUND",
                    "Provisioning operation could not be located when verifying uncertain commit.");
            }

            var tenantId = reader.GetGuid(0);
            var status = ProvisioningOperationStatusExtensions.ParseCode(reader.GetString(1));
            var completedAtUtc = reader.IsDBNull(2) ? (DateTimeOffset?)null : reader.GetFieldValue<DateTimeOffset>(2);
            var operationalState = TenantOperationalStateExtensions.ParseCode(reader.GetString(3));

            await reader.CloseAsync();
            await transaction.CommitAsync(cancellationToken);

            if (tenantId != expectedTenantId)
            {
                return TenantActivationResult.IncompatibleState(
                    "TENANT_OPERATION_MISMATCH",
                    "Provisioning operation tenant mismatch observed while verifying uncertain commit.");
            }

            if (status == ProvisioningOperationStatus.Completed
                && operationalState == TenantOperationalState.Activa
                && completedAtUtc.HasValue)
            {
                return TenantActivationResult.AlreadyCompleted(completedAtUtc.Value);
            }

            if (status != ProvisioningOperationStatus.Completed
                && operationalState == TenantOperationalState.PendienteAdmin)
            {
                return TenantActivationResult.TransientFailure(
                    "ACTIVATION_COMMIT_NOT_PERSISTED",
                    "Verified with row-share lock on a fresh connection that atomic activation did not persist; safe to retry activation without re-running confirmed stages.");
            }

            return TenantActivationResult.IncompatibleState(
                "INCONSISTENT_ACTIVATION_STATE",
                $"Inconsistent durable state observed after uncertain commit (TenantState={operationalState.ToCode()}, OperationStatus={status.ToCode()}).");
        }
        catch (OperationCanceledException)
        {
            return BuildUncertainCommitResult();
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.LockNotAvailable || IsTransientPostgresFailure(ex))
        {
            // Bloqueo aún retenido por la transacción previa o contención transitoria: nunca declarar rollback.
            return BuildUncertainCommitResult();
        }
        catch (PostgresException ex)
        {
            return TenantActivationResult.IncompatibleState(
                "ACTIVATION_DB_CONSTRAINT_CONFLICT",
                $"Unexpected PostgreSQL state during uncertain-commit reconciliation ({ex.SqlState}).");
        }
        catch (NpgsqlException)
        {
            return BuildUncertainCommitResult();
        }
        catch (TimeoutException)
        {
            return BuildUncertainCommitResult();
        }
        catch (IOException)
        {
            return BuildUncertainCommitResult();
        }
    }

    private static TenantActivationResult BuildUncertainCommitResult() =>
        TenantActivationResult.UncertainCommit(
            "ACTIVATION_UNCERTAIN_COMMIT",
            "Outcome of atomic tenant activation commit could not be verified due to connection failure; verification retry scheduled without duplicating stages.");

    private static async Task<LockedActivationOperationRow?> LockOperationForActivationAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid operationId,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT tenant_id,
                   status,
                   completed_at_utc,
                   lease_owner,
                   lease_until_utc,
                   lease_version,
                   infrastructure_stage_state,
                   service_databases_stage_state,
                   clinical_stage_state,
                   identity_stage_state,
                   infrastructure_resource_ref,
                   clinical_migration_version,
                   clinical_encryption_key_version,
                   clinical_encryption_key_fingerprint,
                   initial_admin_account_id,
                   EXISTS (SELECT 1 FROM platform.service_database_preparation_evidence AS evidence
                           WHERE evidence.operation_id = op.id AND evidence.revision = @preparationRevision)
            FROM platform.tenant_provisioning_operations AS op
            WHERE id = @operationId
            FOR UPDATE;
            """;

        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("operationId", operationId);
        command.Parameters.AddWithValue("preparationRevision", ServiceDatabasePreparationEvidence.CurrentRevision);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new LockedActivationOperationRow(
            TenantId: reader.GetGuid(0),
            Status: ProvisioningOperationStatusExtensions.ParseCode(reader.GetString(1)),
            CompletedAtUtc: reader.IsDBNull(2) ? null : reader.GetFieldValue<DateTimeOffset>(2),
            LeaseOwner: reader.IsDBNull(3) ? null : reader.GetString(3),
            LeaseUntilUtc: reader.IsDBNull(4) ? null : reader.GetFieldValue<DateTimeOffset>(4),
            LeaseVersion: reader.GetInt64(5),
            InfrastructureStageState: ProvisioningStageStateExtensions.ParseCode(reader.GetString(6)),
            ServiceDatabasesStageState: ProvisioningStageStateExtensions.ParseCode(reader.GetString(7)),
            ClinicalStageState: ProvisioningStageStateExtensions.ParseCode(reader.GetString(8)),
            IdentityStageState: ProvisioningStageStateExtensions.ParseCode(reader.GetString(9)),
            InfrastructureResourceRef: reader.IsDBNull(10) ? null : reader.GetString(10),
            ClinicalMigrationVersion: reader.IsDBNull(11) ? null : reader.GetString(11),
            ClinicalEncryptionKeyVersion: reader.IsDBNull(12) ? null : checked((uint)reader.GetInt64(12)),
            ClinicalEncryptionKeyFingerprint: reader.IsDBNull(13) ? null : reader.GetFieldValue<byte[]>(13),
            InitialAdminAccountId: reader.IsDBNull(14) ? null : reader.GetString(14),
            HasCurrentServiceDatabaseEvidence: reader.GetBoolean(15));
    }

    private static async Task<LockedActivationTenantRow?> LockTenantForActivationAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid tenantId,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT id,
                   operational_state,
                   max_active_accounts
            FROM platform.tenants
            WHERE id = @tenantId
            FOR UPDATE;
            """;

        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("tenantId", tenantId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new LockedActivationTenantRow(
            TenantId: reader.GetGuid(0),
            OperationalState: TenantOperationalStateExtensions.ParseCode(reader.GetString(1)),
            MaxActiveAccounts: reader.IsDBNull(2) ? null : reader.GetInt32(2));
    }

    private static TenantActivationResult? EvaluateActivationLockState(
        LockedActivationOperationRow opRow,
        LockedActivationTenantRow tenantRow,
        ProvisioningLeaseToken token,
        DateTimeOffset nowUtc,
        bool realProvisioningAdaptersUsed,
        bool realActivationEnabled,
        bool requireCurrentServiceDatabaseEvidence)
    {
        if (opRow.Status == ProvisioningOperationStatus.Completed
            && tenantRow.OperationalState == TenantOperationalState.Activa
            && opRow.CompletedAtUtc.HasValue)
        {
            return TenantActivationResult.AlreadyCompleted(opRow.CompletedAtUtc.Value);
        }

        if (opRow.Status == ProvisioningOperationStatus.Completed
            || tenantRow.OperationalState == TenantOperationalState.Activa)
        {
            return TenantActivationResult.IncompatibleState(
                "INCONSISTENT_ACTIVATION_STATE",
                $"Tenant '{tenantRow.OperationalState.ToCode()}' and operation '{opRow.Status.ToCode()}' are incoherent for activation.");
        }

        if (opRow.Status != ProvisioningOperationStatus.InProgress
            || !string.Equals(opRow.LeaseOwner, token.LeaseOwner, StringComparison.Ordinal)
            || opRow.LeaseVersion != token.LeaseVersion
            || !opRow.LeaseUntilUtc.HasValue
            || opRow.LeaseUntilUtc.Value <= nowUtc)
        {
            return TenantActivationResult.LeaseLost();
        }

        // H-04 integration seam: ratified clinical key backup confirmation will plug into
        // TenantActivationPrerequisites / ValidateActivationPrerequisites right alongside key evidence.
        var prerequisites = new TenantActivationPrerequisites(
            TenantDatabaseInstanceReady: opRow.InfrastructureStageState == ProvisioningStageState.Confirmed,
            InfrastructureResourceRef: opRow.InfrastructureResourceRef,
            ServiceDatabasesPrepared: opRow.ServiceDatabasesStageState == ProvisioningStageState.Confirmed &&
                (!requireCurrentServiceDatabaseEvidence || opRow.HasCurrentServiceDatabaseEvidence),
            ClinicalPrepared: opRow.ClinicalStageState == ProvisioningStageState.Confirmed,
            ClinicalMigrationVersion: opRow.ClinicalMigrationVersion,
            ClinicalEncryptionKeyVersion: opRow.ClinicalEncryptionKeyVersion,
            ClinicalEncryptionKeyFingerprint: opRow.ClinicalEncryptionKeyFingerprint,
            IdentityInitialAdminReady: opRow.IdentityStageState == ProvisioningStageState.Confirmed,
            InitialAdminAccountId: opRow.InitialAdminAccountId,
            RealProvisioningAdaptersUsed: realProvisioningAdaptersUsed,
            RealActivationEnabled: realActivationEnabled);

        if (!Tenant.ValidateActivationPrerequisites(
                tenantRow.OperationalState,
                tenantRow.MaxActiveAccounts,
                prerequisites,
                out var unmetRequirements))
        {
            var primaryError = unmetRequirements[0];
            return TenantActivationResult.PrerequisiteUnmet(primaryError.Code, primaryError.Message);
        }

        return null;
    }

    private static async Task<bool> UpdateTenantActiveAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid tenantId,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        const string sql = """
            UPDATE platform.tenants
            SET operational_state = 'ACTIVA',
                updated_at_utc = @utcNow,
                concurrency_stamp = @concurrencyStamp
            WHERE id = @tenantId
              AND operational_state = 'PENDIENTE_ADMIN'
              AND max_active_accounts >= 1;
            """;

        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("tenantId", tenantId);
        command.Parameters.AddWithValue("utcNow", nowUtc);
        command.Parameters.AddWithValue("concurrencyStamp", Guid.NewGuid());

        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    private static async Task<bool> UpdateOperationCompletedAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        ProvisioningLeaseToken token,
        Guid tenantId,
        DateTimeOffset completedAtUtc,
        DateTimeOffset leaseCheckUtcNow,
        CancellationToken cancellationToken)
    {
        const string sql = """
            UPDATE platform.tenant_provisioning_operations
            SET status = 'COMPLETED',
                completed_at_utc = @completedAtUtc,
                updated_at_utc = @completedAtUtc,
                lease_owner = NULL,
                lease_until_utc = NULL,
                next_attempt_at_utc = NULL,
                manual_intervention_required = FALSE,
                last_error_code = NULL,
                last_error_summary = NULL,
                concurrency_stamp = @concurrencyStamp
            WHERE id = @id
              AND tenant_id = @tenantId
              AND status = 'IN_PROGRESS'
              AND lease_owner = @leaseOwner
              AND lease_version = @leaseVersion
              AND lease_until_utc > @utcNow;
            """;

        await using var command = new NpgsqlCommand(sql, connection, transaction);
        AddFenceParameters(command, token, leaseCheckUtcNow);
        command.Parameters.AddWithValue("tenantId", tenantId);
        command.Parameters.AddWithValue("completedAtUtc", completedAtUtc);

        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    private static bool IsTransientPostgresFailure(PostgresException exception) =>
        exception.IsTransient
        || exception.SqlState is PostgresErrorCodes.SerializationFailure
            or PostgresErrorCodes.DeadlockDetected
            or PostgresErrorCodes.LockNotAvailable;

    private static async Task SafeRollbackAsync(NpgsqlTransaction? transaction)
    {
        if (transaction is null)
        {
            return;
        }

        try
        {
            await transaction.RollbackAsync(CancellationToken.None);
        }
        catch (PostgresException)
        {
        }
        catch (NpgsqlException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }

    private static async Task SafeDisposeAsync(NpgsqlTransaction? transaction, NpgsqlConnection? connection)
    {
        if (transaction is not null)
        {
            try
            {
                await transaction.DisposeAsync();
            }
            catch (NpgsqlException)
            {
            }
            catch (IOException)
            {
            }
            catch (InvalidOperationException)
            {
            }
        }

        if (connection is not null)
        {
            try
            {
                await connection.DisposeAsync();
            }
            catch (NpgsqlException)
            {
            }
            catch (IOException)
            {
            }
            catch (InvalidOperationException)
            {
            }
        }
    }

    private sealed record LockedActivationOperationRow(
        Guid TenantId,
        ProvisioningOperationStatus Status,
        DateTimeOffset? CompletedAtUtc,
        string? LeaseOwner,
        DateTimeOffset? LeaseUntilUtc,
        long LeaseVersion,
        ProvisioningStageState InfrastructureStageState,
        ProvisioningStageState ServiceDatabasesStageState,
        ProvisioningStageState ClinicalStageState,
        ProvisioningStageState IdentityStageState,
        string? InfrastructureResourceRef,
        string? ClinicalMigrationVersion,
        uint? ClinicalEncryptionKeyVersion,
        byte[]? ClinicalEncryptionKeyFingerprint,
        string? InitialAdminAccountId,
        bool HasCurrentServiceDatabaseEvidence);

    private sealed record LockedActivationTenantRow(
        Guid TenantId,
        TenantOperationalState OperationalState,
        int? MaxActiveAccounts);

    private static void AddFenceParameters(NpgsqlCommand command, ProvisioningLeaseToken token, DateTimeOffset utcNow)
    {
        command.Parameters.AddWithValue("id", token.OperationId);
        command.Parameters.AddWithValue("leaseOwner", token.LeaseOwner);
        command.Parameters.AddWithValue("leaseVersion", token.LeaseVersion);
        command.Parameters.AddWithValue("utcNow", utcNow);
        command.Parameters.AddWithValue("concurrencyStamp", Guid.NewGuid());
    }

    private static string ValidateWorkerId(string workerId)
    {
        if (string.IsNullOrWhiteSpace(workerId))
        {
            throw new ArgumentException("WorkerId is required.", nameof(workerId));
        }

        var trimmed = workerId.Trim();
        if (trimmed.Length > TenantProvisioningOperation.LeaseOwnerMaxLength)
        {
            throw new ArgumentException(
                $"WorkerId must not exceed {TenantProvisioningOperation.LeaseOwnerMaxLength} characters.",
                nameof(workerId));
        }

        return trimmed;
    }

    private static string GetStageColumnName(ProvisioningStage stage) => stage switch
    {
        ProvisioningStage.InfrastructureInstance => "infrastructure_stage_state",
        ProvisioningStage.ServiceDatabases => "service_databases_stage_state",
        ProvisioningStage.ClinicalPreparation => "clinical_stage_state",
        ProvisioningStage.IdentityPreparation => "identity_stage_state",
        _ => throw new ArgumentOutOfRangeException(nameof(stage), stage, "Unsupported provisioning stage.")
    };

    private static string? GetTechnicalReferenceColumnName(ProvisioningStage stage) => stage switch
    {
        ProvisioningStage.InfrastructureInstance => "infrastructure_resource_ref",
        ProvisioningStage.ServiceDatabases => null,
        ProvisioningStage.ClinicalPreparation => "clinical_migration_version",
        ProvisioningStage.IdentityPreparation => "initial_admin_account_id",
        _ => throw new ArgumentOutOfRangeException(nameof(stage), stage, "Unsupported provisioning stage.")
    };

    public async Task<ResumeProvisioningOperationResult> TryResumeAdapterStoppedOperationAsync(
        Guid operationId,
        DateTimeOffset utcNow,
        int maxTotalAttempts,
        Func<ProvisioningStage, bool> isStageSupported,
        CancellationToken cancellationToken,
        bool realActivationEnabled = false,
        Func<Guid, Guid, uint, byte[], ClinicalKeyBackupEvidenceResult>? validateClinicalKeyBackupEvidence = null,
        bool requireCurrentServiceDatabaseEvidence = false)
    {
        if (operationId == Guid.Empty)
        {
            return new ResumeProvisioningOperationResult(
                ResumeProvisioningOperationOutcome.NotFound,
                operationId,
                Summary: "OperationId must be a non-empty UUID.");
        }

        ArgumentNullException.ThrowIfNull(isStageSupported);

        var nowUtc = utcNow.ToUniversalTime();

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);

        var row = await LockOperationForResumptionAsync(connection, transaction, operationId,
            requireCurrentServiceDatabaseEvidence, cancellationToken);
        if (row is null)
        {
            await SafeRollbackAsync(transaction);
            return new ResumeProvisioningOperationResult(
                ResumeProvisioningOperationOutcome.NotFound,
                operationId,
                Summary: "Provisioning operation was not found.");
        }

        var rejection = EvaluateResumptionEligibility(
            operationId,
            row,
            nowUtc,
            maxTotalAttempts,
            isStageSupported,
            realActivationEnabled,
            validateClinicalKeyBackupEvidence);

        if (rejection is not null)
        {
            await SafeRollbackAsync(transaction);
            return rejection;
        }

        const string requeueSql = """
            UPDATE platform.tenant_provisioning_operations
            SET manual_intervention_required = FALSE,
                next_attempt_at_utc = @utcNow,
                last_error_code = NULL,
                last_error_summary = NULL,
                updated_at_utc = @utcNow,
                concurrency_stamp = @concurrencyStamp
            WHERE id = @operationId
              AND status = 'FAILED_RETRYABLE'
              AND manual_intervention_required = TRUE
              AND lease_owner IS NULL;
            """;

        await using (var updateCommand = new NpgsqlCommand(requeueSql, connection, transaction))
        {
            updateCommand.Parameters.AddWithValue("operationId", operationId);
            updateCommand.Parameters.AddWithValue("utcNow", nowUtc);
            updateCommand.Parameters.AddWithValue("concurrencyStamp", Guid.NewGuid());

            if (await updateCommand.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                await SafeRollbackAsync(transaction);
                return new ResumeProvisioningOperationResult(
                    ResumeProvisioningOperationOutcome.InvalidStatusOrReason,
                    operationId,
                    row.TenantId,
                    row.NextStage,
                    row.AttemptCount,
                    "Operation state changed concurrently during controlled resumption.");
            }
        }

        await transaction.CommitAsync(cancellationToken);

        var resumedSummary = row.NextStage is { } next
            ? $"Operation re-queued for ordinary worker acquisition at stage '{next.ToCode()}'."
            : "Operation re-queued for ordinary worker acquisition to execute final atomic tenant activation.";

        return new ResumeProvisioningOperationResult(
            ResumeProvisioningOperationOutcome.Resumed,
            operationId,
            row.TenantId,
            row.NextStage,
            row.AttemptCount,
            resumedSummary);
    }

    private static async Task<LockedResumptionRow?> LockOperationForResumptionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid operationId,
        bool requireCurrentServiceDatabaseEvidence,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT op.tenant_id,
                   t.operational_state,
                   t.max_active_accounts,
                   op.status,
                   op.manual_intervention_required,
                   op.last_error_code,
                   op.lease_owner,
                   op.lease_until_utc,
                   op.attempt_count,
                   op.infrastructure_stage_state,
                   op.service_databases_stage_state,
                   op.clinical_stage_state,
                   op.identity_stage_state,
                   op.next_attempt_at_utc,
                   op.infrastructure_resource_ref,
                   op.clinical_migration_version,
                   op.clinical_encryption_key_version,
                   op.clinical_encryption_key_fingerprint,
                   op.initial_admin_account_id,
                   EXISTS (SELECT 1 FROM platform.service_database_preparation_evidence AS evidence
                           WHERE evidence.operation_id = op.id AND evidence.revision = @preparationRevision)
            FROM platform.tenant_provisioning_operations AS op
            INNER JOIN platform.tenants AS t ON t.id = op.tenant_id
            WHERE op.id = @operationId
            FOR UPDATE OF op;
            """;

        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("operationId", operationId);
        command.Parameters.AddWithValue("preparationRevision", ServiceDatabasePreparationEvidence.CurrentRevision);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var infraState = reader.GetString(9);
        var dbState = reader.GetString(10);
        var lastErrorCode = reader.IsDBNull(5) ? null : reader.GetString(5);
        if (requireCurrentServiceDatabaseEvidence && !reader.GetBoolean(19) && lastErrorCode == "ADAPTER_NOT_CONFIGURED")
        {
            dbState = "VERIFICATION_REQUIRED";
        }
        var clinicalState = reader.GetString(11);
        var identityState = reader.GetString(12);

        return new LockedResumptionRow(
            TenantId: reader.GetGuid(0),
            OperationalState: reader.GetString(1),
            MaxActiveAccounts: reader.IsDBNull(2) ? null : reader.GetInt32(2),
            Status: reader.GetString(3),
            ManualInterventionRequired: reader.GetBoolean(4),
            LastErrorCode: lastErrorCode,
            LeaseOwner: reader.IsDBNull(6) ? null : reader.GetString(6),
            LeaseUntilUtc: reader.IsDBNull(7) ? null : reader.GetFieldValue<DateTimeOffset>(7),
            AttemptCount: reader.GetInt32(8),
            NextStage: ResolveNextStageFromCodes(infraState, dbState, clinicalState, identityState),
            NextAttemptAtUtc: reader.IsDBNull(13) ? null : reader.GetFieldValue<DateTimeOffset>(13),
            InfrastructureResourceRef: reader.IsDBNull(14) ? null : reader.GetString(14),
            ClinicalMigrationVersion: reader.IsDBNull(15) ? null : reader.GetString(15),
            ClinicalEncryptionKeyVersion: reader.IsDBNull(16) ? null : checked((uint)reader.GetInt64(16)),
            ClinicalEncryptionKeyFingerprint: reader.IsDBNull(17) ? null : reader.GetFieldValue<byte[]>(17),
            InitialAdminAccountId: reader.IsDBNull(18) ? null : reader.GetString(18));
    }

    private static ResumeProvisioningOperationResult? EvaluateResumptionEligibility(
        Guid operationId,
        LockedResumptionRow row,
        DateTimeOffset nowUtc,
        int maxTotalAttempts,
        Func<ProvisioningStage, bool> isStageSupported,
        bool realActivationEnabled,
        Func<Guid, Guid, uint, byte[], ClinicalKeyBackupEvidenceResult>? validateClinicalKeyBackupEvidence)
    {
        if (!string.Equals(row.OperationalState, TenantOperationalStateExtensions.PendienteAdminCode, StringComparison.Ordinal))
        {
            return new ResumeProvisioningOperationResult(
                ResumeProvisioningOperationOutcome.TenantNotPendingAdmin,
                operationId,
                row.TenantId,
                row.NextStage,
                row.AttemptCount,
                $"Tenant operational state '{row.OperationalState}' is not eligible for resumption.");
        }

        if (row.LeaseOwner is not null
            || (row.LeaseUntilUtc.HasValue && row.LeaseUntilUtc.Value > nowUtc)
            || string.Equals(row.Status, ProvisioningOperationStatusExtensions.InProgressCode, StringComparison.Ordinal))
        {
            return new ResumeProvisioningOperationResult(
                ResumeProvisioningOperationOutcome.ActiveLease,
                operationId,
                row.TenantId,
                row.NextStage,
                row.AttemptCount,
                "Operation currently has an active lease or is in progress.");
        }

        if (string.Equals(row.Status, ProvisioningOperationStatusExtensions.FailedRetryableCode, StringComparison.Ordinal)
            && !row.ManualInterventionRequired
            && row.NextAttemptAtUtc.HasValue)
        {
            return new ResumeProvisioningOperationResult(
                ResumeProvisioningOperationOutcome.AlreadyResumedOrNoPendingStage,
                operationId,
                row.TenantId,
                row.NextStage,
                row.AttemptCount,
                "Operation is already scheduled for worker acquisition.");
        }

        if (!string.Equals(row.Status, ProvisioningOperationStatusExtensions.FailedRetryableCode, StringComparison.Ordinal)
            || !row.ManualInterventionRequired)
        {
            return new ResumeProvisioningOperationResult(
                ResumeProvisioningOperationOutcome.InvalidStatusOrReason,
                operationId,
                row.TenantId,
                row.NextStage,
                row.AttemptCount,
                $"Operation status '{row.Status}' and reason '{row.LastErrorCode ?? "NONE"}' are not eligible for controlled resumption.");
        }

        if (row.AttemptCount >= maxTotalAttempts)
        {
            return new ResumeProvisioningOperationResult(
                ResumeProvisioningOperationOutcome.AttemptBudgetExhausted,
                operationId,
                row.TenantId,
                row.NextStage,
                row.AttemptCount,
                $"Attempt count ({row.AttemptCount}) reached configured budget ({maxTotalAttempts}).");
        }

        if (row.NextStage is { } nextStage)
        {
            if (nextStage == ProvisioningStage.ClinicalPreparation
                && string.Equals(row.LastErrorCode, "CLINICAL_KEY_BACKUP_REQUIRED", StringComparison.Ordinal))
            {
                return EvaluateClinicalBackupResumptionEligibility(
                    operationId,
                    row,
                    isStageSupported,
                    validateClinicalKeyBackupEvidence);
            }

            if (!string.Equals(row.LastErrorCode, "ADAPTER_NOT_CONFIGURED", StringComparison.Ordinal))
            {
                return new ResumeProvisioningOperationResult(
                    ResumeProvisioningOperationOutcome.InvalidStatusOrReason,
                    operationId,
                    row.TenantId,
                    nextStage,
                    row.AttemptCount,
                    $"Operation status '{row.Status}' and reason '{row.LastErrorCode ?? "NONE"}' are not eligible for controlled adapter resumption.");
            }

            if (!isStageSupported(nextStage))
            {
                return new ResumeProvisioningOperationResult(
                    ResumeProvisioningOperationOutcome.NextStageAdapterNotConfigured,
                    operationId,
                    row.TenantId,
                    nextStage,
                    row.AttemptCount,
                    $"Next pending stage '{nextStage.ToCode()}' is not enabled in current worker configuration.");
            }

            return null;
        }

        // Todas las etapas ya confirmadas: solo elegible si quedó estacionada por REAL_ACTIVATION_NOT_ENABLED.
        if (!string.Equals(row.LastErrorCode, "REAL_ACTIVATION_NOT_ENABLED", StringComparison.Ordinal))
        {
            return new ResumeProvisioningOperationResult(
                ResumeProvisioningOperationOutcome.AlreadyResumedOrNoPendingStage,
                operationId,
                row.TenantId,
                null,
                row.AttemptCount,
                "All provisioning stages are already confirmed.");
        }

        if (!realActivationEnabled)
        {
            return new ResumeProvisioningOperationResult(
                ResumeProvisioningOperationOutcome.AlreadyResumedOrNoPendingStage,
                operationId,
                row.TenantId,
                null,
                row.AttemptCount,
                "All provisioning stages are confirmed and real tenant activation is disabled in current worker configuration (ProvisioningWorker:RealActivationEnabled=false).");
        }

        var activationPrerequisites = new TenantActivationPrerequisites(
            TenantDatabaseInstanceReady: true,
            InfrastructureResourceRef: row.InfrastructureResourceRef,
            ServiceDatabasesPrepared: true,
            ClinicalPrepared: true,
            ClinicalMigrationVersion: row.ClinicalMigrationVersion,
            ClinicalEncryptionKeyVersion: row.ClinicalEncryptionKeyVersion,
            ClinicalEncryptionKeyFingerprint: row.ClinicalEncryptionKeyFingerprint,
            IdentityInitialAdminReady: true,
            InitialAdminAccountId: row.InitialAdminAccountId,
            RealProvisioningAdaptersUsed: true,
            RealActivationEnabled: true);

        if (!Tenant.ValidateActivationPrerequisites(
                TenantOperationalStateExtensions.ParseCode(row.OperationalState),
                row.MaxActiveAccounts,
                activationPrerequisites,
                out var unmetRequirements))
        {
            var firstError = unmetRequirements[0];
            return new ResumeProvisioningOperationResult(
                ResumeProvisioningOperationOutcome.ActivationPrerequisitesUnmet,
                operationId,
                row.TenantId,
                null,
                row.AttemptCount,
                $"Operation cannot be resumed for activation: {firstError.Code} ({firstError.Message})");
        }

        return null;
    }

    private static ResumeProvisioningOperationResult? EvaluateClinicalBackupResumptionEligibility(
        Guid operationId,
        LockedResumptionRow row,
        Func<ProvisioningStage, bool> isStageSupported,
        Func<Guid, Guid, uint, byte[], ClinicalKeyBackupEvidenceResult>? validateClinicalKeyBackupEvidence)
    {
        if (!isStageSupported(ProvisioningStage.ClinicalPreparation))
        {
            return new ResumeProvisioningOperationResult(
                ResumeProvisioningOperationOutcome.NextStageAdapterNotConfigured,
                operationId,
                row.TenantId,
                ProvisioningStage.ClinicalPreparation,
                row.AttemptCount,
                $"Next pending stage '{ProvisioningStage.ClinicalPreparation.ToCode()}' is not enabled in current worker configuration.");
        }

        if (row.ClinicalEncryptionKeyVersion is null
            || row.ClinicalEncryptionKeyVersion.Value < TenantProvisioningOperation.InitialClinicalEncryptionKeyVersion
            || row.ClinicalEncryptionKeyFingerprint is not { Length: TenantProvisioningOperation.ClinicalEncryptionKeyFingerprintLength })
        {
            return new ResumeProvisioningOperationResult(
                ResumeProvisioningOperationOutcome.ClinicalKeyBackupEvidenceRequired,
                operationId,
                row.TenantId,
                ProvisioningStage.ClinicalPreparation,
                row.AttemptCount,
                "Durable Clinical encryption key version and 32-byte fingerprint must be present before verifying backup evidence.");
        }

        if (validateClinicalKeyBackupEvidence is null)
        {
            return new ResumeProvisioningOperationResult(
                ResumeProvisioningOperationOutcome.ClinicalKeyBackupEvidenceRequired,
                operationId,
                row.TenantId,
                ProvisioningStage.ClinicalPreparation,
                row.AttemptCount,
                "Clinical encryption key backup evidence validator is unavailable.");
        }

        var validation = validateClinicalKeyBackupEvidence(
            row.TenantId,
            operationId,
            row.ClinicalEncryptionKeyVersion.Value,
            row.ClinicalEncryptionKeyFingerprint);

        return validation.IsValid
            ? null
            : new ResumeProvisioningOperationResult(
                ResumeProvisioningOperationOutcome.ClinicalKeyBackupEvidenceRequired,
                operationId,
                row.TenantId,
                ProvisioningStage.ClinicalPreparation,
                row.AttemptCount,
                validation.SafeSummary);
    }

    private sealed record LockedResumptionRow(
        Guid TenantId,
        string OperationalState,
        int? MaxActiveAccounts,
        string Status,
        bool ManualInterventionRequired,
        string? LastErrorCode,
        string? LeaseOwner,
        DateTimeOffset? LeaseUntilUtc,
        int AttemptCount,
        ProvisioningStage? NextStage,
        DateTimeOffset? NextAttemptAtUtc,
        string? InfrastructureResourceRef,
        string? ClinicalMigrationVersion,
        uint? ClinicalEncryptionKeyVersion,
        byte[]? ClinicalEncryptionKeyFingerprint,
        string? InitialAdminAccountId);

    private static ProvisioningStage? ResolveNextStageFromCodes(
        string infrastructureState,
        string serviceDatabasesState,
        string clinicalState,
        string identityState)
    {
        if (!string.Equals(infrastructureState, "CONFIRMED", StringComparison.Ordinal))
        {
            return ProvisioningStage.InfrastructureInstance;
        }

        if (!string.Equals(serviceDatabasesState, "CONFIRMED", StringComparison.Ordinal))
        {
            return ProvisioningStage.ServiceDatabases;
        }

        if (!string.Equals(clinicalState, "CONFIRMED", StringComparison.Ordinal))
        {
            return ProvisioningStage.ClinicalPreparation;
        }

        if (!string.Equals(identityState, "CONFIRMED", StringComparison.Ordinal))
        {
            return ProvisioningStage.IdentityPreparation;
        }

        return null;
    }
}
