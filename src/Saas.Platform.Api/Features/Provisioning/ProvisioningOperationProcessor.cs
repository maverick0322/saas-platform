using Saas.Platform.Api.Domain;

namespace Saas.Platform.Api.Features.Provisioning;

public enum ProvisioningCycleOutcome
{
    Idle = 0,
    DeferredRetry = 1,
    RetriesExhausted = 2,
    TerminalFailed = 3,
    LeaseLost = 4,
    SimulatedRejected = 5,
    AdapterNotConfigured = 6,
    AwaitingRealActivation = 7,
    InvalidEvidence = 8,
    Completed = 9,
    ActivationConflict = 10,
    AwaitingClinicalKeyBackup = 11
}

public sealed record ProvisioningCycleResult(
    ProvisioningCycleOutcome Outcome,
    Guid? OperationId = null,
    long? LeaseVersion = null,
    int? AttemptCount = null,
    ProvisioningStage? LastStage = null);

/// <summary>
/// Procesador por ciclo de una operación de aprovisionamiento con arrendamiento cercado (fencing),
/// progreso por etapa y barrera obligatoria contra activaciones simuladas o falsas (PLAT-02C).
/// </summary>
public sealed class ProvisioningOperationProcessor(
    ProvisioningLeaseStore leaseStore,
    IProvisioningStageExecutor stageExecutor,
    TimeProvider timeProvider,
    ProvisioningWorkerOptions options,
    ILogger<ProvisioningOperationProcessor> logger)
{
    public async Task<ProvisioningCycleResult> ProcessNextAsync(
        string workerId,
        CancellationToken cancellationToken)
    {
        options.Validate();

        var utcNow = timeProvider.GetUtcNow().ToUniversalTime();
        var expiredCount = await leaseStore.MarkExpiredExhaustedLeasesAsync(
            utcNow,
            options.MaxTotalAttempts,
            cancellationToken);

        if (expiredCount > 0)
        {
            logger.LogWarning(
                "Marked {ExpiredCount} expired provisioning operation(s) at attempt cap for manual intervention.",
                expiredCount);
        }

        var acquired = await leaseStore.TryAcquireNextAsync(
            workerId,
            utcNow,
            options.LeaseDuration,
            options.MaxTotalAttempts,
            cancellationToken);

        if (acquired is null)
        {
            return new ProvisioningCycleResult(ProvisioningCycleOutcome.Idle);
        }

        var current = acquired;
        logger.LogInformation(
            "Acquired provisioning operation {OperationId} for tenant {TenantId} ({ProvisioningRequestId}) attempt {AttemptCount} with lease version {LeaseVersion}.",
            current.Token.OperationId,
            current.TenantId,
            current.ProvisioningRequestId,
            current.AttemptCount,
            current.Token.LeaseVersion);

        foreach (var stage in ProvisioningStageExtensions.OrderedStages)
        {
            var stageState = current.GetStageState(stage);
            var requiresReconciliation = stage == ProvisioningStage.ServiceDatabases &&
                stageExecutor.RequiresCurrentServiceDatabaseEvidence && !current.HasCurrentServiceDatabaseEvidence;
            if (stageState == ProvisioningStageState.Confirmed && !requiresReconciliation)
            {
                continue;
            }

            var leaseLostFlag = 0;
            var lastKnownLeaseUntilTicks = current.LeaseUntilUtc.UtcTicks;

            using var stageCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using var renewalStopCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

            var keyEvidenceWriter = new LeaseFencedKeyEvidenceWriter(
                leaseStore,
                current.Token,
                timeProvider,
                stageCts,
                () => Volatile.Read(ref leaseLostFlag) == 1,
                () => Volatile.Write(ref leaseLostFlag, 1),
                (keyVersion, fingerprint) => current = current.WithClinicalEncryptionKeyEvidence(keyVersion, fingerprint));

            var context = new ProvisioningStageContext(
                OperationId: current.Token.OperationId,
                TenantId: current.TenantId,
                TenantPublicId: current.TenantPublicId,
                TenantName: current.TenantName,
                ProvisioningRequestId: current.ProvisioningRequestId,
                InitialAdminFullName: current.InitialAdminFullName,
                InitialAdminEmail: current.InitialAdminEmail,
                Stage: stage,
                RequiresVerification: stageState == ProvisioningStageState.VerificationRequired ||
                    (stageState == ProvisioningStageState.Confirmed && requiresReconciliation),
                AttemptCount: current.AttemptCount,
                InfrastructureResourceRef: current.InfrastructureResourceRef,
                ClinicalMigrationVersion: current.ClinicalMigrationVersion,
                InitialAdminAccountId: current.InitialAdminAccountId,
                ClinicalEncryptionKeyVersion: current.ClinicalEncryptionKeyVersion,
                ClinicalEncryptionKeyFingerprint: current.ClinicalEncryptionKeyFingerprint,
                KeyEvidenceWriter: keyEvidenceWriter);

            var renewalTask = RunLeaseRenewalLoopAsync(
                current.Token,
                options.LeaseDuration,
                options.LeaseRenewalInterval,
                stageCts,
                () => Volatile.Write(ref leaseLostFlag, 1),
                renewedUntilUtc => Interlocked.Exchange(ref lastKnownLeaseUntilTicks, renewedUntilUtc.UtcTicks),
                () => Interlocked.Read(ref lastKnownLeaseUntilTicks),
                renewalStopCts.Token);

            ProvisioningStageResult stageResult;
            try
            {
                stageResult = await stageExecutor.ExecuteStageAsync(context, stageCts.Token);
            }
            catch (OperationCanceledException) when (Volatile.Read(ref leaseLostFlag) == 1 && !cancellationToken.IsCancellationRequested)
            {
                return LogAndReturnLeaseLost(current, stage);
            }
            finally
            {
                await renewalStopCts.CancelAsync();
                try
                {
                    await renewalTask;
                }
                catch (OperationCanceledException)
                {
                }
            }

            if (Volatile.Read(ref leaseLostFlag) == 1)
            {
                return LogAndReturnLeaseLost(current, stage);
            }

            current = current with
            {
                LeaseUntilUtc = new DateTimeOffset(Interlocked.Read(ref lastKnownLeaseUntilTicks), TimeSpan.Zero)
            };

            var afterStageUtc = timeProvider.GetUtcNow().ToUniversalTime();

            switch (stageResult.Outcome)
            {
                case ProvisioningStageOutcomeKind.StageVerified:
                {
                    if (stageExecutor.SupportsRealProvisioning &&
                        (!HasValidRealTechnicalReference(stage, stageResult.TechnicalReference) ||
                         (requiresReconciliation && stageResult.TechnicalReference != ServiceDatabasePreparationEvidence.CurrentRevision)))
                    {
                        return await ReleaseRetryableFailureAsync(
                            current,
                            markStageVerificationRequired: stageState == ProvisioningStageState.Confirmed ? null : stage,
                            errorCode: "INVALID_TECHNICAL_REFERENCE",
                            errorSummary: $"Confirmed stage '{stage.ToCode()}' did not provide a valid technical reference.",
                            utcNow: afterStageUtc,
                            forceManualIntervention: true,
                            outcomeWhenReleased: ProvisioningCycleOutcome.InvalidEvidence,
                            lastStage: stage,
                            cancellationToken: cancellationToken);
                    }

                    var recorded = await leaseStore.TryRecordStageConfirmedAsync(
                        current.Token,
                        stage,
                        stageResult.TechnicalReference,
                        afterStageUtc,
                        cancellationToken);

                    if (!recorded)
                    {
                        return LogAndReturnLeaseLost(current, stage);
                    }

                    current = current.WithStageConfirmed(stage, stageResult.TechnicalReference);
                    break;
                }

                case ProvisioningStageOutcomeKind.SimulatedOnly:
                    return await ReleaseRetryableFailureAsync(
                        current,
                        markStageVerificationRequired: stageState == ProvisioningStageState.Confirmed ? null : stage,
                        errorCode: stageResult.ErrorCode ?? "SIMULATED_EVIDENCE_REJECTED",
                        errorSummary: stageResult.ErrorSummary
                            ?? $"Simulated response for stage '{stage.ToCode()}' cannot be recorded as confirmed evidence.",
                        utcNow: afterStageUtc,
                        forceManualIntervention: true,
                        outcomeWhenReleased: ProvisioningCycleOutcome.SimulatedRejected,
                        lastStage: stage,
                        cancellationToken: cancellationToken);

                case ProvisioningStageOutcomeKind.AdapterNotConfigured:
                    return await ReleaseRetryableFailureAsync(
                        current,
                        markStageVerificationRequired: null,
                        errorCode: stageResult.ErrorCode ?? "ADAPTER_NOT_CONFIGURED",
                        errorSummary: stageResult.ErrorSummary
                            ?? $"No external adapter configured for stage '{stage.ToCode()}'.",
                        utcNow: afterStageUtc,
                        forceManualIntervention: true,
                        outcomeWhenReleased: ProvisioningCycleOutcome.AdapterNotConfigured,
                        lastStage: stage,
                        cancellationToken: cancellationToken);

                case ProvisioningStageOutcomeKind.BackupEvidenceRequired:
                    return await ReleaseRetryableFailureAsync(
                        current,
                        markStageVerificationRequired: null,
                        errorCode: stageResult.ErrorCode ?? "CLINICAL_KEY_BACKUP_REQUIRED",
                        errorSummary: stageResult.ErrorSummary
                            ?? "Accredited Clinical encryption key backup evidence is required before invoking Clinical.",
                        utcNow: afterStageUtc,
                        forceManualIntervention: true,
                        outcomeWhenReleased: ProvisioningCycleOutcome.AwaitingClinicalKeyBackup,
                        lastStage: stage,
                        cancellationToken: cancellationToken);

                case ProvisioningStageOutcomeKind.UncertainTimeout:
                    return await ReleaseRetryableFailureAsync(
                        current,
                        markStageVerificationRequired: stageState == ProvisioningStageState.Confirmed ? null : stage,
                        errorCode: stageResult.ErrorCode ?? "STAGE_TIMEOUT_UNCERTAIN",
                        errorSummary: stageResult.ErrorSummary
                            ?? $"External timeout during stage '{stage.ToCode()}'; verification required before proceeding.",
                        utcNow: afterStageUtc,
                        forceManualIntervention: false,
                        outcomeWhenReleased: ProvisioningCycleOutcome.DeferredRetry,
                        lastStage: stage,
                        cancellationToken: cancellationToken);

                case ProvisioningStageOutcomeKind.TransientFailure:
                    return await ReleaseRetryableFailureAsync(
                        current,
                        markStageVerificationRequired: null,
                        errorCode: stageResult.ErrorCode ?? "TRANSIENT_STAGE_FAILURE",
                        errorSummary: stageResult.ErrorSummary
                            ?? $"Transient error executing stage '{stage.ToCode()}'.",
                        utcNow: afterStageUtc,
                        forceManualIntervention: false,
                        outcomeWhenReleased: ProvisioningCycleOutcome.DeferredRetry,
                        lastStage: stage,
                        cancellationToken: cancellationToken);

                case ProvisioningStageOutcomeKind.TerminalFailure:
                {
                    var released = await leaseStore.TryReleaseWithTerminalFailureAsync(
                        current.Token,
                        stageResult.ErrorCode ?? "TERMINAL_STAGE_FAILURE",
                        stageResult.ErrorSummary
                            ?? $"Non-recoverable error executing stage '{stage.ToCode()}'.",
                        afterStageUtc,
                        cancellationToken);

                    if (!released)
                    {
                        return LogAndReturnLeaseLost(current, stage);
                    }

                    logger.LogError(
                        "Provisioning operation {OperationId} transitioned to FAILED_TERMINAL at stage {Stage} on attempt {AttemptCount}.",
                        current.Token.OperationId,
                        stage.ToCode(),
                        current.AttemptCount);

                    return new ProvisioningCycleResult(
                        ProvisioningCycleOutcome.TerminalFailed,
                        current.Token.OperationId,
                        current.Token.LeaseVersion,
                        current.AttemptCount,
                        stage);
                }

                default:
                    throw new ArgumentOutOfRangeException(
                        nameof(stageResult),
                        stageResult.Outcome,
                        "Unsupported stage outcome kind.");
            }
        }

        return await FinalizeTenantActivationAsync(current, cancellationToken);
    }

    private async Task<ProvisioningCycleResult> FinalizeTenantActivationAsync(
        AcquiredProvisioningOperation current,
        CancellationToken cancellationToken)
    {
        var completionCheckUtc = timeProvider.GetUtcNow().ToUniversalTime();

        if (!options.RealActivationEnabled)
        {
            var parked = await leaseStore.TryReleaseWithRecoverableFailureAsync(
                current.Token,
                markStageVerificationRequired: null,
                errorCode: "REAL_ACTIVATION_NOT_ENABLED",
                errorSummary: stageExecutor.SupportsRealProvisioning
                    ? "Effective tenant activation is disabled by ProvisioningWorker:RealActivationEnabled=false."
                    : "All stages evaluated without real external adapters; tenant remains PENDIENTE_ADMIN.",
                utcNow: completionCheckUtc,
                nextAttemptAtUtc: null,
                manualInterventionRequired: true,
                cancellationToken: cancellationToken);

            if (!parked)
            {
                return LogAndReturnLeaseLost(current, ProvisioningStage.IdentityPreparation);
            }

            logger.LogInformation(
                "Provisioning operation {OperationId} parked safely at AwaitingRealActivation; tenant {TenantId} remains PENDIENTE_ADMIN.",
                current.Token.OperationId,
                current.TenantId);

            return new ProvisioningCycleResult(
                ProvisioningCycleOutcome.AwaitingRealActivation,
                current.Token.OperationId,
                current.Token.LeaseVersion,
                current.AttemptCount,
                ProvisioningStage.IdentityPreparation);
        }

        if (!stageExecutor.SupportsRealProvisioning)
        {
            return await ReleaseRetryableFailureAsync(
                current,
                markStageVerificationRequired: null,
                errorCode: "SIMULATED_EVIDENCE_REJECTED",
                errorSummary: "Simulated provisioning executor cannot perform effective tenant activation.",
                utcNow: completionCheckUtc,
                forceManualIntervention: true,
                outcomeWhenReleased: ProvisioningCycleOutcome.SimulatedRejected,
                lastStage: ProvisioningStage.IdentityPreparation,
                cancellationToken: cancellationToken);
        }

        var activationResult = await leaseStore.TryCompleteAndActivateTenantAsync(
            current.Token,
            current.TenantId,
            timeProvider,
            realProvisioningAdaptersUsed: true,
            realActivationEnabled: true,
            cancellationToken,
            requireCurrentServiceDatabaseEvidence: stageExecutor.RequiresCurrentServiceDatabaseEvidence);

        return activationResult.Status switch
        {
            TenantActivationStatus.Activated or TenantActivationStatus.AlreadyCompleted =>
                LogAndReturnCompleted(current, activationResult),

            TenantActivationStatus.LeaseLost =>
                LogAndReturnLeaseLost(current, ProvisioningStage.IdentityPreparation),

            TenantActivationStatus.TransientFailure or TenantActivationStatus.UncertainCommit =>
                await HandleUncertainOrTransientActivationFailureAsync(current, activationResult, cancellationToken),

            TenantActivationStatus.PrerequisiteUnmet or TenantActivationStatus.IncompatibleState =>
                await ReleaseActivationConflictAsync(current, activationResult, timeProvider.GetUtcNow().ToUniversalTime(), cancellationToken),

            _ => throw new ArgumentOutOfRangeException(
                nameof(activationResult),
                activationResult.Status,
                "Unsupported tenant activation status.")
        };
    }

    private async Task<ProvisioningCycleResult> HandleUncertainOrTransientActivationFailureAsync(
        AcquiredProvisioningOperation current,
        TenantActivationResult activationResult,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }

        var releaseResult = await ReleaseRetryableFailureAsync(
            current,
            markStageVerificationRequired: null,
            errorCode: activationResult.ErrorCode ?? "ACTIVATION_TRANSIENT_FAILURE",
            errorSummary: activationResult.ErrorSummary
                ?? "Transient error finalizing atomic tenant activation.",
            utcNow: timeProvider.GetUtcNow().ToUniversalTime(),
            forceManualIntervention: false,
            outcomeWhenReleased: ProvisioningCycleOutcome.DeferredRetry,
            lastStage: ProvisioningStage.IdentityPreparation,
            cancellationToken: cancellationToken);

        // Si el release cercado no afectó filas, verificar en conexión fresca si la operación ya completó antes de declarar pérdida de lease.
        if (releaseResult.Outcome == ProvisioningCycleOutcome.LeaseLost)
        {
            var reconciled = await leaseStore.InspectActivationOutcomeAfterUncertainCommitAsync(
                current.Token.OperationId,
                current.TenantId,
                cancellationToken);

            if (reconciled.Succeeded)
            {
                return LogAndReturnCompleted(current, reconciled);
            }
        }

        return releaseResult;
    }

    private ProvisioningCycleResult LogAndReturnCompleted(
        AcquiredProvisioningOperation current,
        TenantActivationResult activationResult)
    {
        logger.LogInformation(
            "Provisioning operation {OperationId} completed and tenant {TenantId} activated to ACTIVA at {CompletedAtUtc} (IdempotentReplay={IdempotentReplay}).",
            current.Token.OperationId,
            current.TenantId,
            activationResult.CompletedAtUtc,
            activationResult.Status == TenantActivationStatus.AlreadyCompleted);

        return new ProvisioningCycleResult(
            ProvisioningCycleOutcome.Completed,
            current.Token.OperationId,
            current.Token.LeaseVersion,
            current.AttemptCount,
            ProvisioningStage.IdentityPreparation);
    }

    private async Task<ProvisioningCycleResult> ReleaseActivationConflictAsync(
        AcquiredProvisioningOperation current,
        TenantActivationResult activationResult,
        DateTimeOffset utcNow,
        CancellationToken cancellationToken)
    {
        var released = await leaseStore.TryReleaseWithTerminalFailureAsync(
            current.Token,
            activationResult.ErrorCode ?? "ACTIVATION_CONFLICT",
            activationResult.ErrorSummary ?? "Tenant activation prerequisites or state invariants were not satisfied.",
            utcNow,
            cancellationToken);

        if (!released)
        {
            return LogAndReturnLeaseLost(current, ProvisioningStage.IdentityPreparation);
        }

        logger.LogError(
            "Provisioning operation {OperationId} failed activation validation for tenant {TenantId} with code {ErrorCode}.",
            current.Token.OperationId,
            current.TenantId,
            activationResult.ErrorCode);

        return new ProvisioningCycleResult(
            ProvisioningCycleOutcome.ActivationConflict,
            current.Token.OperationId,
            current.Token.LeaseVersion,
            current.AttemptCount,
            ProvisioningStage.IdentityPreparation);
    }

    private async Task<ProvisioningCycleResult> ReleaseRetryableFailureAsync(
        AcquiredProvisioningOperation current,
        ProvisioningStage? markStageVerificationRequired,
        string errorCode,
        string errorSummary,
        DateTimeOffset utcNow,
        bool forceManualIntervention,
        ProvisioningCycleOutcome outcomeWhenReleased,
        ProvisioningStage lastStage,
        CancellationToken cancellationToken)
    {
        var retriesExhausted = current.AttemptCount >= options.MaxTotalAttempts;
        var manualIntervention = forceManualIntervention || retriesExhausted;
        DateTimeOffset? nextAttemptAtUtc = manualIntervention
            ? null
            : utcNow.Add(options.CalculateRetryBackoff(current.AttemptCount));

        var released = await leaseStore.TryReleaseWithRecoverableFailureAsync(
            current.Token,
            markStageVerificationRequired,
            errorCode,
            errorSummary,
            utcNow,
            nextAttemptAtUtc,
            manualIntervention,
            cancellationToken);

        if (!released)
        {
            return LogAndReturnLeaseLost(current, lastStage);
        }

        var finalOutcome = !forceManualIntervention && retriesExhausted
            ? ProvisioningCycleOutcome.RetriesExhausted
            : outcomeWhenReleased;

        logger.LogWarning(
            "Provisioning operation {OperationId} released at stage {Stage} with outcome {Outcome} (attempt {AttemptCount}/{MaxTotalAttempts}, manualIntervention={ManualIntervention}).",
            current.Token.OperationId,
            lastStage.ToCode(),
            finalOutcome,
            current.AttemptCount,
            options.MaxTotalAttempts,
            manualIntervention);

        return new ProvisioningCycleResult(
            finalOutcome,
            current.Token.OperationId,
            current.Token.LeaseVersion,
            current.AttemptCount,
            lastStage);
    }

    private ProvisioningCycleResult LogAndReturnLeaseLost(
        AcquiredProvisioningOperation current,
        ProvisioningStage stage)
    {
        logger.LogWarning(
            "Provisioning worker lost lease fencing for operation {OperationId} (leaseVersion={LeaseVersion}) at stage {Stage}.",
            current.Token.OperationId,
            current.Token.LeaseVersion,
            stage.ToCode());

        return new ProvisioningCycleResult(
            ProvisioningCycleOutcome.LeaseLost,
            current.Token.OperationId,
            current.Token.LeaseVersion,
            current.AttemptCount,
            stage);
    }

    private async Task RunLeaseRenewalLoopAsync(
        ProvisioningLeaseToken token,
        TimeSpan leaseDuration,
        TimeSpan renewalInterval,
        CancellationTokenSource stageCts,
        Action markLeaseLost,
        Action<DateTimeOffset> updateLeaseUntil,
        Func<long> getLastKnownLeaseUntilTicks,
        CancellationToken renewalStopToken)
    {
        using var timer = new PeriodicTimer(renewalInterval, timeProvider);
        while (await timer.WaitForNextTickAsync(renewalStopToken))
        {
            var nowUtc = timeProvider.GetUtcNow().ToUniversalTime();
            try
            {
                var renewed = await leaseStore.TryRenewLeaseAsync(
                    token,
                    nowUtc,
                    leaseDuration,
                    renewalStopToken);

                if (renewed)
                {
                    updateLeaseUntil(nowUtc.Add(leaseDuration));
                    continue;
                }

                markLeaseLost();
                await stageCts.CancelAsync();
                return;
            }
            catch (OperationCanceledException) when (renewalStopToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "Transient error renewing lease for operation {OperationId} (leaseVersion={LeaseVersion}).",
                    token.OperationId,
                    token.LeaseVersion);

                if (timeProvider.GetUtcNow().ToUniversalTime().UtcTicks >= getLastKnownLeaseUntilTicks())
                {
                    markLeaseLost();
                    await stageCts.CancelAsync();
                    return;
                }
            }
        }
    }

    private static bool HasValidRealTechnicalReference(ProvisioningStage stage, string? technicalReference)
    {
        if (stage == ProvisioningStage.ServiceDatabases)
        {
            return true;
        }

        try
        {
            var sanitized = TenantProvisioningOperation.SanitizeTechnicalReference(technicalReference);
            if (string.IsNullOrWhiteSpace(sanitized)
                || !string.Equals(sanitized, technicalReference, StringComparison.Ordinal))
            {
                return false;
            }

            return stage != ProvisioningStage.IdentityPreparation
                || (Guid.TryParse(sanitized, out var adminId) && adminId != Guid.Empty);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private sealed class LeaseFencedKeyEvidenceWriter(
        ProvisioningLeaseStore leaseStore,
        ProvisioningLeaseToken token,
        TimeProvider timeProvider,
        CancellationTokenSource stageCts,
        Func<bool> isLeaseLost,
        Action markLeaseLost,
        Action<uint, byte[]> onPersisted) : IClinicalKeyEvidenceWriter
    {
        public async Task<ClinicalKeyEvidencePersistStatus> TryPersistAsync(
            uint keyVersion,
            ReadOnlyMemory<byte> fingerprint,
            CancellationToken cancellationToken)
        {
            if (isLeaseLost())
            {
                return ClinicalKeyEvidencePersistStatus.LeaseLost;
            }

            var status = await leaseStore.TryPersistClinicalEncryptionKeyEvidenceAsync(
                token,
                keyVersion,
                fingerprint,
                timeProvider.GetUtcNow(),
                cancellationToken);

            if (status == ClinicalKeyEvidencePersistStatus.Persisted)
            {
                onPersisted(keyVersion, fingerprint.ToArray());
            }
            else if (status == ClinicalKeyEvidencePersistStatus.LeaseLost)
            {
                markLeaseLost();
                await stageCts.CancelAsync();
            }

            return status;
        }
    }
}
