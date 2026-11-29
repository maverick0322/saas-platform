using System.Security.Cryptography;

namespace Saas.Platform.Api.Features.Provisioning;

internal enum ClinicalKeyProvisioningOutcome
{
    Ready = 0,
    LeaseLost = 1,
    UncertainTimeout = 2,
    TransientFailure = 3,
    TerminalFailure = 4
}

internal sealed record ClinicalKeyProvisioningResult(
    ClinicalKeyProvisioningOutcome Outcome,
    uint KeyVersion = 0,
    byte[]? KeyFingerprint = null,
    string? ErrorCode = null,
    string? ErrorSummary = null)
{
    public static ClinicalKeyProvisioningResult Ready(uint keyVersion, byte[] fingerprint)
        => new(ClinicalKeyProvisioningOutcome.Ready, keyVersion, [.. fingerprint]);

    public static ClinicalKeyProvisioningResult LeaseLost()
        => new(ClinicalKeyProvisioningOutcome.LeaseLost);

    public static ClinicalKeyProvisioningResult Uncertain(string errorCode, string errorSummary)
        => new(ClinicalKeyProvisioningOutcome.UncertainTimeout, ErrorCode: errorCode, ErrorSummary: errorSummary);

    public static ClinicalKeyProvisioningResult Transient(string errorCode, string errorSummary)
        => new(ClinicalKeyProvisioningOutcome.TransientFailure, ErrorCode: errorCode, ErrorSummary: errorSummary);

    public static ClinicalKeyProvisioningResult Terminal(string errorCode, string errorSummary)
        => new(ClinicalKeyProvisioningOutcome.TerminalFailure, ErrorCode: errorCode, ErrorSummary: errorSummary);
}

/// <summary>
/// Implementa el aprovisionamiento inicial y la matriz estricta de conciliación de claves AES-256-GCM
/// para Clinical entre evidencia durable (PostgreSQL) y el Secret Opaque en Kubernetes (PLAT-05C).
/// </summary>
internal sealed class ClinicalEncryptionKeyProvisioner(
    ICloudNativePgServiceDatabaseResourcesClient resourcesClient,
    ILogger<ClinicalEncryptionKeyProvisioner> logger)
{
    public async Task<ClinicalKeyProvisioningResult> EnsureKeyProvisionedAsync(
        ProvisioningStageContext context,
        ClinicalPreparationOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(options);
        cancellationToken.ThrowIfCancellationRequested();

        if (!TryReadDurableEvidenceState(context, out var hasDurableEvidence, out var corruptFailure))
        {
            return corruptFailure!;
        }

        var secretResult = await resourcesClient.GetSecretAsync(
            options.EncryptionKeySecret.Namespace,
            options.EncryptionKeySecret.Name,
            cancellationToken);

        if (secretResult.Status != KubernetesResourceCallStatus.Found)
        {
            return MapSecretReadFailure(secretResult);
        }

        var secretSnapshot = secretResult.Snapshot!;
        if (!IsValidEncryptionKeySecret(secretSnapshot))
        {
            return ClinicalKeyProvisioningResult.Terminal(
                "CLINICAL_KEY_SECRET_CONFLICT",
                "Pre-existing Clinical encryption key Secret is deleting, not Opaque, or lacks expected metadata.");
        }

        if (hasDurableEvidence)
        {
            return EvaluateDurablePresent(context, secretSnapshot);
        }

        return await HandleDurableAbsentAsync(context, options, secretSnapshot, cancellationToken);
    }

    private ClinicalKeyProvisioningResult EvaluateDurablePresent(
        ProvisioningStageContext context,
        KubernetesSecretSnapshot secretSnapshot)
    {
        var keyVersion = context.ClinicalEncryptionKeyVersion!.Value;
        var expectedFingerprint = context.ClinicalEncryptionKeyFingerprint!;
        var entryKey = ClinicalEncryptionKeyFingerprint.BuildSecretEntryKey(context.TenantId, keyVersion);

        if (!secretSnapshot.Data.TryGetValue(entryKey, out var existingBase64))
        {
            logger.LogWarning(
                "Durable encryption key evidence exists for tenant {TenantId} version {KeyVersion}, but Kubernetes Secret entry is missing; stopping for recovery.",
                context.TenantId,
                keyVersion);

            return ClinicalKeyProvisioningResult.Terminal(
                "CLINICAL_KEY_RECOVERY_REQUIRED",
                "Durable Clinical encryption key fingerprint exists, but the key is missing from Kubernetes and requires recovery of the original key.");
        }

        if (!ClinicalEncryptionKeyFingerprint.TryDecodeCanonicalBase64Key(existingBase64, out var rawKey))
        {
            return ClinicalKeyProvisioningResult.Terminal(
                "CLINICAL_KEY_FINGERPRINT_MISMATCH",
                "Existing Clinical encryption key entry in Kubernetes is not a valid canonical 32-byte Base64 key.");
        }

        try
        {
            var computedFingerprint = ClinicalEncryptionKeyFingerprint.Compute(context.TenantId, keyVersion, rawKey);
            if (!ClinicalEncryptionKeyFingerprint.AreFingerprintsEqual(expectedFingerprint, computedFingerprint))
            {
                logger.LogWarning(
                    "Clinical encryption key fingerprint mismatch detected for tenant {TenantId} version {KeyVersion}.",
                    context.TenantId,
                    keyVersion);

                return ClinicalKeyProvisioningResult.Terminal(
                    "CLINICAL_KEY_FINGERPRINT_MISMATCH",
                    "Existing Clinical encryption key in Kubernetes does not match the durable cryptographic fingerprint.");
            }

            return ClinicalKeyProvisioningResult.Ready(keyVersion, expectedFingerprint);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(rawKey);
        }
    }

    private async Task<ClinicalKeyProvisioningResult> HandleDurableAbsentAsync(
        ProvisioningStageContext context,
        ClinicalPreparationOptions options,
        KubernetesSecretSnapshot initialSecretSnapshot,
        CancellationToken cancellationToken)
    {
        var entryKey = ClinicalEncryptionKeyFingerprint.BuildSecretEntryKey(
            context.TenantId,
            ClinicalEncryptionKeyFingerprint.InitialKeyVersion);

        if (initialSecretSnapshot.Data.ContainsKey(entryKey)
            || ClinicalEncryptionKeyFingerprint.HasAnyTenantKeyEntry(initialSecretSnapshot.Data, context.TenantId))
        {
            logger.LogWarning(
                "Clinical encryption key already exists in Kubernetes for tenant {TenantId} without durable fingerprint evidence; stopping for reconciliation.",
                context.TenantId);

            return ClinicalKeyProvisioningResult.Terminal(
                "CLINICAL_KEY_RECONCILIATION_REQUIRED",
                "A Clinical encryption key already exists in Kubernetes without durable fingerprint evidence; operation stopped for reconciliation.");
        }

        if (!string.IsNullOrWhiteSpace(context.ClinicalMigrationVersion))
        {
            return ClinicalKeyProvisioningResult.Terminal(
                "CLINICAL_KEY_RECONCILIATION_REQUIRED",
                "Cannot generate a new initial Clinical encryption key when prior clinical preparation evidence already exists.");
        }

        if (context.KeyEvidenceWriter is null)
        {
            return ClinicalKeyProvisioningResult.Terminal(
                "CLINICAL_KEY_EVIDENCE_WRITER_MISSING",
                "Provisioning context cannot persist durable cryptographic key evidence under lease fencing.");
        }

        var rawKey = ClinicalEncryptionKeyFingerprint.GenerateRawKey();
        try
        {
            var keyVersion = ClinicalEncryptionKeyFingerprint.InitialKeyVersion;
            var fingerprint = ClinicalEncryptionKeyFingerprint.Compute(context.TenantId, keyVersion, rawKey);
            var canonicalBase64 = ClinicalEncryptionKeyFingerprint.EncodeCanonicalBase64(rawKey);

            // Registrar primero la huella durable bajo fencing del lease antes de publicar la clave en Kubernetes.
            var persistStatus = await context.KeyEvidenceWriter.TryPersistAsync(
                keyVersion,
                fingerprint,
                cancellationToken);

            switch (persistStatus)
            {
                case ClinicalKeyEvidencePersistStatus.LeaseLost:
                    return ClinicalKeyProvisioningResult.LeaseLost();

                case ClinicalKeyEvidencePersistStatus.AlreadyPresentConflict:
                    return ClinicalKeyProvisioningResult.Terminal(
                        "CLINICAL_KEY_RECONCILIATION_REQUIRED",
                        "Durable Clinical encryption key evidence was already recorded before key generation completed.");

                case ClinicalKeyEvidencePersistStatus.Persisted:
                    break;

                default:
                    throw new ArgumentOutOfRangeException(nameof(persistStatus), persistStatus, "Unsupported persist status.");
            }

            cancellationToken.ThrowIfCancellationRequested();

            return await WriteKeyToSecretAsync(
                context,
                options,
                initialSecretSnapshot,
                keyVersion,
                fingerprint,
                entryKey,
                canonicalBase64,
                cancellationToken);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(rawKey);
        }
    }

    private async Task<ClinicalKeyProvisioningResult> WriteKeyToSecretAsync(
        ProvisioningStageContext context,
        ClinicalPreparationOptions options,
        KubernetesSecretSnapshot currentSecretSnapshot,
        uint keyVersion,
        byte[] fingerprint,
        string entryKey,
        string canonicalBase64,
        CancellationToken cancellationToken)
    {
        var snapshot = currentSecretSnapshot;

        for (var attempt = 0; attempt < options.KeyDistributionMaxConcurrencyRetries; attempt++)
        {
            if (attempt > 0)
            {
                var reloadResult = await resourcesClient.GetSecretAsync(
                    options.EncryptionKeySecret.Namespace,
                    options.EncryptionKeySecret.Name,
                    cancellationToken);

                if (reloadResult.Status != KubernetesResourceCallStatus.Found)
                {
                    return MapSecretWriteReloadFailure(reloadResult);
                }

                snapshot = reloadResult.Snapshot!;
                if (!IsValidEncryptionKeySecret(snapshot))
                {
                    return ClinicalKeyProvisioningResult.Terminal(
                        "CLINICAL_KEY_SECRET_CONFLICT",
                        "Pre-existing Clinical encryption key Secret became invalid during concurrency retry.");
                }
            }

            var conflictCheck = CheckPreWriteConflict(context.TenantId, snapshot, entryKey, canonicalBase64);
            if (conflictCheck is not null)
            {
                return conflictCheck;
            }

            var updatedData = new Dictionary<string, string>(snapshot.Data, StringComparer.Ordinal)
            {
                [entryKey] = canonicalBase64
            };

            var replaceResult = await resourcesClient.ReplaceSecretDataAsync(
                options.EncryptionKeySecret.Namespace,
                options.EncryptionKeySecret.Name,
                snapshot,
                updatedData,
                cancellationToken);

            switch (replaceResult.Status)
            {
                case KubernetesResourceCallStatus.Replaced:
                    return ClinicalKeyProvisioningResult.Ready(keyVersion, fingerprint);

                case KubernetesResourceCallStatus.Conflict:
                    continue;

                case KubernetesResourceCallStatus.TimeoutUncertain:
                    logger.LogWarning(
                        "Timed out writing Clinical encryption key for tenant {TenantId} after durable fingerprint registration; verification required.",
                        context.TenantId);
                    return ClinicalKeyProvisioningResult.Uncertain(
                        "CLINICAL_KEY_DISTRIBUTION_TIMEOUT_UNCERTAIN",
                        "Timed out persisting Clinical encryption key in Kubernetes after recording durable fingerprint; verification required.");

                case KubernetesResourceCallStatus.TransientError:
                    return ClinicalKeyProvisioningResult.Transient(
                        replaceResult.ErrorCode ?? "CLINICAL_KEY_K8S_UNAVAILABLE",
                        "Kubernetes API was temporarily unavailable while storing Clinical encryption key.");

                default:
                    return ClinicalKeyProvisioningResult.Terminal(
                        replaceResult.ErrorCode ?? "CLINICAL_KEY_DISTRIBUTION_FAILED",
                        "Kubernetes API rejected storing the Clinical encryption key while preserving durable evidence.");
            }
        }

        return ClinicalKeyProvisioningResult.Transient(
            "CLINICAL_KEY_CONCURRENCY_EXHAUSTED",
            "Concurrent updates exhausted retries while storing the Clinical encryption key; durable evidence was preserved for verification.");
    }

    private static ClinicalKeyProvisioningResult? CheckPreWriteConflict(
        Guid tenantId,
        KubernetesSecretSnapshot snapshot,
        string entryKey,
        string expectedCanonicalBase64)
    {
        if (snapshot.Data.TryGetValue(entryKey, out var concurrentEntry))
        {
            return string.Equals(concurrentEntry, expectedCanonicalBase64, StringComparison.Ordinal)
                ? null
                : ClinicalKeyProvisioningResult.Terminal(
                    "CLINICAL_KEY_FINGERPRINT_MISMATCH",
                    "Clinical encryption key Secret already contains an incompatible entry for this tenant.");
        }

        if (ClinicalEncryptionKeyFingerprint.HasAnyTenantKeyEntry(snapshot.Data, tenantId))
        {
            return ClinicalKeyProvisioningResult.Terminal(
                "CLINICAL_KEY_RECONCILIATION_REQUIRED",
                "Clinical encryption key Secret contains another version for this tenant.");
        }

        return null;
    }

    private static bool TryReadDurableEvidenceState(
        ProvisioningStageContext context,
        out bool hasDurableEvidence,
        out ClinicalKeyProvisioningResult? failure)
    {
        var hasVersion = context.ClinicalEncryptionKeyVersion.HasValue;
        var hasFingerprint = context.ClinicalEncryptionKeyFingerprint is not null;

        if (!hasVersion && !hasFingerprint)
        {
            hasDurableEvidence = false;
            failure = null;
            return true;
        }

        if (!hasVersion
            || !hasFingerprint
            || context.ClinicalEncryptionKeyVersion!.Value < ClinicalEncryptionKeyFingerprint.InitialKeyVersion
            || context.ClinicalEncryptionKeyFingerprint!.Length != ClinicalEncryptionKeyFingerprint.FingerprintByteLength)
        {
            hasDurableEvidence = false;
            failure = ClinicalKeyProvisioningResult.Terminal(
                "CLINICAL_KEY_EVIDENCE_CORRUPT",
                "Persisted Clinical encryption key evidence is incomplete or invalid.");
            return false;
        }

        hasDurableEvidence = true;
        failure = null;
        return true;
    }

    private static bool IsValidEncryptionKeySecret(KubernetesSecretSnapshot snapshot)
    {
        if (!string.IsNullOrWhiteSpace(snapshot.DeletionTimestamp))
        {
            return false;
        }

        if (!string.Equals(snapshot.Type, ServiceDatabaseTarget.OpaqueSecretType, StringComparison.Ordinal))
        {
            return false;
        }

        if (snapshot.Labels.ContainsKey(ServiceDatabaseTarget.CnpgClusterLabelKey)
            || snapshot.Labels.ContainsKey(ServiceDatabaseTarget.CnpgReloadLabelKey))
        {
            return false;
        }

        return snapshot.Labels.TryGetValue(CloudNativePgClusterSpec.ManagedByLabelKey, out var managedBy)
            && string.Equals(managedBy, CloudNativePgClusterSpec.ManagedByLabelValue, StringComparison.Ordinal)
            && snapshot.Labels.TryGetValue(ServiceDatabaseTarget.PurposeLabelKey, out var purpose)
            && string.Equals(purpose, ClinicalEncryptionKeyFingerprint.EncryptionKeyPurposeLabelValue, StringComparison.Ordinal)
            && snapshot.Labels.TryGetValue(ServiceDatabaseTarget.ServiceLabelKey, out var service)
            && string.Equals(service, ServiceDatabaseTarget.Clinical.ServiceKey, StringComparison.Ordinal);
    }

    private static ClinicalKeyProvisioningResult MapSecretReadFailure(KubernetesResourceCallResult<KubernetesSecretSnapshot> result)
        => result.Status switch
        {
            KubernetesResourceCallStatus.NotFound => ClinicalKeyProvisioningResult.Terminal(
                "CLINICAL_KEY_SECRET_MISSING",
                "Pre-existing Clinical encryption key Secret was not found."),
            KubernetesResourceCallStatus.TimeoutUncertain => ClinicalKeyProvisioningResult.Uncertain(
                result.ErrorCode ?? "CLINICAL_KEY_K8S_TIMEOUT_UNCERTAIN",
                result.ErrorSummary ?? "Kubernetes API timed out while reading Clinical encryption key Secret."),
            KubernetesResourceCallStatus.TransientError => ClinicalKeyProvisioningResult.Transient(
                result.ErrorCode ?? "CLINICAL_KEY_K8S_UNAVAILABLE",
                result.ErrorSummary ?? "Kubernetes API is temporarily unavailable while reading Clinical encryption key Secret."),
            _ => ClinicalKeyProvisioningResult.Terminal(
                result.ErrorCode ?? "CLINICAL_KEY_SECRET_CONFLICT",
                result.ErrorSummary ?? "Kubernetes API rejected reading Clinical encryption key Secret.")
        };

    private static ClinicalKeyProvisioningResult MapSecretWriteReloadFailure(KubernetesResourceCallResult<KubernetesSecretSnapshot> result)
        => result.Status switch
        {
            KubernetesResourceCallStatus.NotFound => ClinicalKeyProvisioningResult.Terminal(
                "CLINICAL_KEY_SECRET_MISSING",
                "Clinical encryption key Secret disappeared after durable fingerprint registration."),
            KubernetesResourceCallStatus.TimeoutUncertain => ClinicalKeyProvisioningResult.Uncertain(
                "CLINICAL_KEY_DISTRIBUTION_TIMEOUT_UNCERTAIN",
                "Kubernetes API timed out reloading Clinical encryption key Secret after durable fingerprint registration."),
            KubernetesResourceCallStatus.TransientError => ClinicalKeyProvisioningResult.Transient(
                result.ErrorCode ?? "CLINICAL_KEY_K8S_UNAVAILABLE",
                "Kubernetes API became temporarily unavailable while retrying Clinical encryption key write."),
            _ => ClinicalKeyProvisioningResult.Terminal(
                result.ErrorCode ?? "CLINICAL_KEY_DISTRIBUTION_FAILED",
                "Kubernetes API rejected reloading Clinical encryption key Secret.")
        };
}
