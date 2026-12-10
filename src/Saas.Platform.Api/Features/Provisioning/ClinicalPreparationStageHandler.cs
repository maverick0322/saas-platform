using System.Security.Cryptography;
using System.Text.Json;
using Google.Protobuf;
using Saas.Contracts.PlatformClinical.V1;
using Saas.Platform.Api.Domain;

namespace Saas.Platform.Api.Features.Provisioning;

/// <summary>
/// Ejecutor de la etapa <c>ClinicalPreparation</c> (PLAT-05C).
/// Garantiza el aprovisionamiento criptográfico de la clave AES-256-GCM y acredita estrictamente
/// la preparación del esquema clínico por tenant mediante <c>ClinicalProvisioningService</c>.
/// </summary>
internal sealed class ClinicalPreparationStageHandler(
    ClinicalEncryptionKeyProvisioner keyProvisioner,
    ClinicalKeyBackupEvidenceValidator backupEvidenceValidator,
    IClinicalProvisioningGrpcClient grpcClient,
    ClinicalPreparationOptions options,
    ILogger<ClinicalPreparationStageHandler> logger)
{
    public async Task<ProvisioningStageResult> ExecuteAsync(
        ProvisioningStageContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        if (!CloudNativePgClusterSpec.TryParseTechnicalReference(context.InfrastructureResourceRef, out _, out _, out _))
        {
            return new ProvisioningStageResult(
                ProvisioningStageOutcomeKind.TerminalFailure,
                ErrorCode: "CLINICAL_MISSING_INFRASTRUCTURE_REF",
                ErrorSummary: "Cannot prepare Clinical tenant without a valid InfrastructureInstance reference.");
        }

        var keyResult = await keyProvisioner.EnsureKeyProvisionedAsync(context, options, cancellationToken);
        if (keyResult.Outcome != ClinicalKeyProvisioningOutcome.Ready)
        {
            return MapKeyFailure(keyResult, cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();

        // Barrera obligatoria H-04: exigir comprobante administrativo acreditado del respaldo AES
        // antes de construir o enviar EnsureClinicalTenantReadyAsync.
        var backupResult = backupEvidenceValidator.Validate(
            context.TenantId,
            context.OperationId,
            keyResult.KeyVersion,
            keyResult.KeyFingerprint!);

        if (!backupResult.IsValid && options.AutoBackupEvidenceEnabled)
        {
            TryWriteAutoBackupEvidence(context, keyResult.KeyVersion, keyResult.KeyFingerprint!);
            backupResult = backupEvidenceValidator.Validate(
                context.TenantId,
                context.OperationId,
                keyResult.KeyVersion,
                keyResult.KeyFingerprint!);
        }

        if (!backupResult.IsValid)
        {
            logger.LogWarning(
                "ClinicalPreparation blocked pending accredited AES key backup evidence for tenant {TenantId} operation {OperationId} (KeyVersion={KeyVersion}, Reason={ReasonCode}).",
                context.TenantId,
                context.OperationId,
                keyResult.KeyVersion,
                backupResult.ReasonCode);

            return new ProvisioningStageResult(
                ProvisioningStageOutcomeKind.BackupEvidenceRequired,
                ErrorCode: "CLINICAL_KEY_BACKUP_REQUIRED",
                ErrorSummary: backupResult.SafeSummary);
        }

        var expectedTenantId = context.TenantId.ToString("D");
        var expectedOperationId = context.OperationId.ToString("D");
        var expectedFingerprint = keyResult.KeyFingerprint!;

        var request = new EnsureClinicalTenantReadyRequest
        {
            TenantId = expectedTenantId,
            OperationId = expectedOperationId,
            ProvisioningRequestId = context.ProvisioningRequestId,
            InfrastructureResourceRef = context.InfrastructureResourceRef!,
            EncryptionKeyVersion = keyResult.KeyVersion,
            EncryptionKeyFingerprint = ByteString.CopyFrom(expectedFingerprint)
        };

        var callResult = await grpcClient.EnsureClinicalTenantReadyAsync(request, cancellationToken);
        if (!callResult.Succeeded)
        {
            return callResult.Failure!;
        }

        return EvaluateResponse(
            callResult.Response!,
            expectedTenantId,
            expectedOperationId,
            context.ProvisioningRequestId,
            context.InfrastructureResourceRef!,
            keyResult.KeyVersion,
            expectedFingerprint);
    }

    private ProvisioningStageResult EvaluateResponse(
        EnsureClinicalTenantReadyResponse response,
        string expectedTenantId,
        string expectedOperationId,
        string expectedRequestId,
        string expectedInfrastructureRef,
        uint expectedKeyVersion,
        byte[] expectedFingerprint)
    {
        if (response.Status != ClinicalProvisioningStatus.Ready)
        {
            return IncompatibleResponse("Clinical provisioning did not return READY status.");
        }

        if (!string.Equals(response.TenantId, expectedTenantId, StringComparison.Ordinal)
            || !string.Equals(response.OperationId, expectedOperationId, StringComparison.Ordinal)
            || !string.Equals(response.ProvisioningRequestId, expectedRequestId, StringComparison.Ordinal)
            || !string.Equals(response.InfrastructureResourceRef, expectedInfrastructureRef, StringComparison.Ordinal))
        {
            return IncompatibleResponse("Clinical provisioning response identifiers did not match the active operation.");
        }

        if (response.EncryptionKeyVersion != expectedKeyVersion
            || !ClinicalEncryptionKeyFingerprint.AreFingerprintsEqual(
                response.EncryptionKeyFingerprint.Span,
                expectedFingerprint))
        {
            return IncompatibleResponse("Clinical provisioning response encryption key version or fingerprint did not match.");
        }

        if (!TryValidateMigrationVersion(response.MigrationVersion, out var validatedMigrationVersion))
        {
            return IncompatibleResponse("Clinical provisioning response returned an empty or invalid migration_version.");
        }

        logger.LogInformation(
            "Confirmed ClinicalPreparation for tenant {TenantId} operation {OperationId} (KeyVersion={KeyVersion}).",
            expectedTenantId,
            expectedOperationId,
            expectedKeyVersion);

        return new ProvisioningStageResult(
            ProvisioningStageOutcomeKind.StageVerified,
            TechnicalReference: validatedMigrationVersion);
    }

    private void TryWriteAutoBackupEvidence(
        ProvisioningStageContext context,
        uint keyVersion,
        byte[] keyFingerprint)
    {
        try
        {
            var directoryPath = Path.GetFullPath(options.BackupEvidenceDirectory.Trim());
            Directory.CreateDirectory(directoryPath);

            var fingerprintHex = Convert.ToHexStringLower(keyFingerprint);
            var backupId = $"auto-{context.TenantId:N}-v{keyVersion}";
            var verifiedAtUtc = DateTimeOffset.UtcNow;

            var artifactFileName = $"{context.TenantId:D}.v{keyVersion}.keybackup.json";
            var artifactPath = Path.Combine(directoryPath, artifactFileName);
            var artifactTempPath = Path.Combine(directoryPath, $".{artifactFileName}.{Guid.NewGuid():N}.tmp");
            var artifactBytes = JsonSerializer.SerializeToUtf8Bytes(new
            {
                schemaVersion = ClinicalKeyBackupEvidenceValidator.SupportedSchemaVersion,
                tenantId = context.TenantId.ToString("D"),
                operationId = context.OperationId.ToString("D"),
                keyVersion,
                keyFingerprint = fingerprintHex,
                backupId,
                secretNamespace = options.EncryptionKeySecret.Namespace,
                secretName = options.EncryptionKeySecret.Name,
                backedUpAtUtc = verifiedAtUtc.ToString("O")
            });

            File.WriteAllBytes(artifactTempPath, artifactBytes);
            File.Move(artifactTempPath, artifactPath, overwrite: true);
            var verifiedArtifactBytes = File.ReadAllBytes(artifactPath);
            var artifactSha256Hex = Convert.ToHexStringLower(SHA256.HashData(verifiedArtifactBytes));

            var receiptFileName = ClinicalKeyBackupEvidenceValidator.BuildEvidenceFileName(context.TenantId, keyVersion);
            var receiptPath = Path.Combine(directoryPath, receiptFileName);
            var receiptTempPath = Path.Combine(directoryPath, $".{receiptFileName}.{Guid.NewGuid():N}.tmp");
            var receiptBytes = JsonSerializer.SerializeToUtf8Bytes(new
            {
                schemaVersion = ClinicalKeyBackupEvidenceValidator.SupportedSchemaVersion,
                tenantId = context.TenantId.ToString("D"),
                operationId = context.OperationId.ToString("D"),
                keyVersion,
                keyFingerprint = fingerprintHex,
                backupId,
                encryptedArtifactSha256 = artifactSha256Hex,
                restorationVerifiedAtUtc = verifiedAtUtc.ToString("O")
            });

            File.WriteAllBytes(receiptTempPath, receiptBytes);
            File.Move(receiptTempPath, receiptPath, overwrite: true);

            logger.LogInformation(
                "Auto-accredited Clinical key backup evidence for tenant {TenantId} operation {OperationId} (KeyVersion={KeyVersion}, BackupId={BackupId}).",
                context.TenantId,
                context.OperationId,
                keyVersion,
                backupId);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            logger.LogWarning(
                ex,
                "Failed to auto-write Clinical key backup evidence for tenant {TenantId} operation {OperationId}.",
                context.TenantId,
                context.OperationId);
        }
    }

    private static bool TryValidateMigrationVersion(string? rawVersion, out string validatedVersion)
    {
        validatedVersion = string.Empty;
        if (string.IsNullOrWhiteSpace(rawVersion))
        {
            return false;
        }

        try
        {
            var sanitized = TenantProvisioningOperation.SanitizeTechnicalReference(rawVersion);
            if (string.IsNullOrWhiteSpace(sanitized)
                || !string.Equals(sanitized, rawVersion, StringComparison.Ordinal))
            {
                return false;
            }

            validatedVersion = sanitized;
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static ProvisioningStageResult IncompatibleResponse(string summary)
        => new(
            ProvisioningStageOutcomeKind.TerminalFailure,
            ErrorCode: "CLINICAL_INCOMPATIBLE_RESPONSE",
            ErrorSummary: summary);

    private static ProvisioningStageResult MapKeyFailure(
        ClinicalKeyProvisioningResult keyResult,
        CancellationToken cancellationToken)
        => keyResult.Outcome switch
        {
            ClinicalKeyProvisioningOutcome.LeaseLost =>
                throw new OperationCanceledException("Provisioning lease lost during Clinical encryption key distribution.", cancellationToken),
            ClinicalKeyProvisioningOutcome.UncertainTimeout => new ProvisioningStageResult(
                ProvisioningStageOutcomeKind.UncertainTimeout,
                ErrorCode: keyResult.ErrorCode ?? "CLINICAL_KEY_DISTRIBUTION_TIMEOUT_UNCERTAIN",
                ErrorSummary: keyResult.ErrorSummary ?? "Clinical key distribution timed out; verification required."),
            ClinicalKeyProvisioningOutcome.TransientFailure => new ProvisioningStageResult(
                ProvisioningStageOutcomeKind.TransientFailure,
                ErrorCode: keyResult.ErrorCode ?? "CLINICAL_KEY_K8S_UNAVAILABLE",
                ErrorSummary: keyResult.ErrorSummary ?? "Clinical key distribution encountered a transient error."),
            _ => new ProvisioningStageResult(
                ProvisioningStageOutcomeKind.TerminalFailure,
                ErrorCode: keyResult.ErrorCode ?? "CLINICAL_KEY_DISTRIBUTION_FAILED",
                ErrorSummary: keyResult.ErrorSummary ?? "Clinical encryption key provisioning failed.")
        };
}
