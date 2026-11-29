using System.Globalization;
using System.Text.Json;
using Saas.Platform.Api.Domain;

namespace Saas.Platform.Api.Features.Provisioning;

public sealed record ClinicalKeyBackupEvidenceResult(
    bool IsValid,
    string ReasonCode,
    string SafeSummary)
{
    public static ClinicalKeyBackupEvidenceResult Valid() =>
        new(true, "BACKUP_EVIDENCE_VALID", "Accredited backup evidence verified.");

    public static ClinicalKeyBackupEvidenceResult Invalid(string reasonCode, string safeSummary) =>
        new(false, reasonCode, safeSummary);
}

/// <summary>
/// Lector y validador estricto de comprobantes administrativos de respaldo criptográfico
/// (<c>{tenantId:D}.v{keyVersion}.backup.json</c>) montados en solo lectura desde ConfigMap (PLAT-H04).
/// </summary>
public sealed class ClinicalKeyBackupEvidenceValidator(ClinicalPreparationOptions options)
{
    public const int SupportedSchemaVersion = 1;
    public const int MaxEvidenceFileBytes = 8192;

    private const int ExpectedPropertyCount = 8;
    private static readonly DateTimeOffset MinRestorationTimestampUtc = new(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly JsonReaderOptions StrictJsonOptions = new()
    {
        CommentHandling = JsonCommentHandling.Disallow,
        AllowTrailingCommas = false
    };

    public static string BuildEvidenceFileName(Guid tenantId, uint keyVersion) =>
        $"{tenantId:D}.v{keyVersion}.backup.json";

    public ClinicalKeyBackupEvidenceResult Validate(
        Guid expectedTenantId,
        Guid expectedOperationId,
        uint expectedKeyVersion,
        ReadOnlySpan<byte> expectedFingerprint)
    {
        if (expectedTenantId == Guid.Empty
            || expectedOperationId == Guid.Empty
            || expectedKeyVersion < TenantProvisioningOperation.InitialClinicalEncryptionKeyVersion
            || expectedFingerprint.Length != TenantProvisioningOperation.ClinicalEncryptionKeyFingerprintLength)
        {
            return ClinicalKeyBackupEvidenceResult.Invalid(
                "BACKUP_EVIDENCE_INVALID_EXPECTED_CONTEXT",
                "Durable key metadata is incomplete; Clinical key backup cannot be accredited.");
        }

        if (!TryResolveEvidenceFilePath(expectedTenantId, expectedKeyVersion, out var filePath, out var pathFailure))
        {
            return pathFailure!;
        }

        if (!TryReadBoundedEvidenceBytes(filePath!, out var rawJsonBytes, out var readFailure))
        {
            return readFailure!;
        }

        return ParseAndValidateReceiptJson(
            rawJsonBytes!,
            expectedTenantId,
            expectedOperationId,
            expectedKeyVersion,
            expectedFingerprint);
    }

    private bool TryResolveEvidenceFilePath(
        Guid tenantId,
        uint keyVersion,
        out string? resolvedFilePath,
        out ClinicalKeyBackupEvidenceResult? failure)
    {
        resolvedFilePath = null;
        failure = null;

        var configuredDir = options.BackupEvidenceDirectory;
        if (string.IsNullOrWhiteSpace(configuredDir)
            || configuredDir.Contains("..", StringComparison.Ordinal)
            || AdministrativeValidation.ContainsControlCharacters(configuredDir))
        {
            failure = ClinicalKeyBackupEvidenceResult.Invalid(
                "BACKUP_EVIDENCE_DIRECTORY_INVALID",
                "Clinical key backup evidence directory is not configured cleanly.");
            return false;
        }

        string fullDirectoryPath;
        string fullFilePath;
        try
        {
            fullDirectoryPath = Path.GetFullPath(configuredDir.Trim());
            var fileName = BuildEvidenceFileName(tenantId, keyVersion);
            fullFilePath = Path.GetFullPath(Path.Combine(fullDirectoryPath, fileName));
        }
        catch (ArgumentException)
        {
            failure = ClinicalKeyBackupEvidenceResult.Invalid(
                "BACKUP_EVIDENCE_DIRECTORY_INVALID",
                "Clinical key backup evidence path could not be resolved safely.");
            return false;
        }
        catch (NotSupportedException)
        {
            failure = ClinicalKeyBackupEvidenceResult.Invalid(
                "BACKUP_EVIDENCE_DIRECTORY_INVALID",
                "Clinical key backup evidence path could not be resolved safely.");
            return false;
        }

        var parentDir = Path.GetDirectoryName(fullFilePath);
        if (!string.Equals(parentDir, fullDirectoryPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), StringComparison.Ordinal))
        {
            failure = ClinicalKeyBackupEvidenceResult.Invalid(
                "BACKUP_EVIDENCE_PATH_TRAVERSAL",
                "Clinical key backup evidence path escaped configured directory.");
            return false;
        }

        if (!Directory.Exists(fullDirectoryPath) || !File.Exists(fullFilePath))
        {
            failure = ClinicalKeyBackupEvidenceResult.Invalid(
                "BACKUP_EVIDENCE_NOT_FOUND",
                "Accredited Clinical encryption key backup evidence file was not found.");
            return false;
        }

        resolvedFilePath = fullFilePath;
        return true;
    }

    private static bool TryReadBoundedEvidenceBytes(
        string filePath,
        out byte[]? rawBytes,
        out ClinicalKeyBackupEvidenceResult? failure)
    {
        rawBytes = null;
        failure = null;

        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists || info.Length <= 0)
            {
                failure = ClinicalKeyBackupEvidenceResult.Invalid(
                    "BACKUP_EVIDENCE_EMPTY",
                    "Clinical encryption key backup evidence file is missing or empty.");
                return false;
            }

            if (info.Length > MaxEvidenceFileBytes)
            {
                failure = ClinicalKeyBackupEvidenceResult.Invalid(
                    "BACKUP_EVIDENCE_OVERSIZED",
                    $"Clinical encryption key backup evidence exceeds maximum allowed size of {MaxEvidenceFileBytes} bytes.");
                return false;
            }

            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var ms = new MemoryStream(checked((int)info.Length));
            var buffer = new byte[Math.Min(4096, MaxEvidenceFileBytes + 1)];
            var totalRead = 0;

            int bytesRead;
            while ((bytesRead = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                totalRead += bytesRead;
                if (totalRead > MaxEvidenceFileBytes)
                {
                    failure = ClinicalKeyBackupEvidenceResult.Invalid(
                        "BACKUP_EVIDENCE_OVERSIZED",
                        $"Clinical encryption key backup evidence exceeds maximum allowed size of {MaxEvidenceFileBytes} bytes.");
                    return false;
                }

                ms.Write(buffer, 0, bytesRead);
            }

            if (totalRead == 0)
            {
                failure = ClinicalKeyBackupEvidenceResult.Invalid(
                    "BACKUP_EVIDENCE_EMPTY",
                    "Clinical encryption key backup evidence file is empty.");
                return false;
            }

            rawBytes = ms.ToArray();
            return true;
        }
        catch (FileNotFoundException)
        {
            failure = ClinicalKeyBackupEvidenceResult.Invalid(
                "BACKUP_EVIDENCE_NOT_FOUND",
                "Accredited Clinical encryption key backup evidence file was not found.");
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            failure = ClinicalKeyBackupEvidenceResult.Invalid(
                "BACKUP_EVIDENCE_NOT_FOUND",
                "Accredited Clinical encryption key backup evidence directory was not found.");
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            failure = ClinicalKeyBackupEvidenceResult.Invalid(
                "BACKUP_EVIDENCE_UNREADABLE",
                "Clinical encryption key backup evidence file could not be read due to file permissions.");
            return false;
        }
        catch (IOException)
        {
            failure = ClinicalKeyBackupEvidenceResult.Invalid(
                "BACKUP_EVIDENCE_UNREADABLE",
                "Clinical encryption key backup evidence file could not be read.");
            return false;
        }
    }

    private static ClinicalKeyBackupEvidenceResult ParseAndValidateReceiptJson(
        byte[] rawJsonBytes,
        Guid expectedTenantId,
        Guid expectedOperationId,
        uint expectedKeyVersion,
        ReadOnlySpan<byte> expectedFingerprint)
    {
        try
        {
            var reader = new Utf8JsonReader(rawJsonBytes, StrictJsonOptions);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return ClinicalKeyBackupEvidenceResult.Invalid(
                    "BACKUP_EVIDENCE_MALFORMED_JSON",
                    "Clinical encryption key backup evidence must be a JSON object.");
            }

            var seenProperties = new HashSet<string>(StringComparer.Ordinal);
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                {
                    if (reader.Read())
                    {
                        return ClinicalKeyBackupEvidenceResult.Invalid(
                            "BACKUP_EVIDENCE_MALFORMED_JSON",
                            "Clinical encryption key backup evidence contains trailing JSON tokens.");
                    }

                    return seenProperties.Count == ExpectedPropertyCount
                        ? ClinicalKeyBackupEvidenceResult.Valid()
                        : ClinicalKeyBackupEvidenceResult.Invalid(
                            "BACKUP_EVIDENCE_MISSING_FIELDS",
                            "Clinical encryption key backup evidence is missing required fields.");
                }

                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    return ClinicalKeyBackupEvidenceResult.Invalid(
                        "BACKUP_EVIDENCE_MALFORMED_JSON",
                        "Clinical encryption key backup evidence JSON structure is invalid.");
                }

                var propertyName = reader.GetString() ?? string.Empty;
                if (!seenProperties.Add(propertyName))
                {
                    return ClinicalKeyBackupEvidenceResult.Invalid(
                        "BACKUP_EVIDENCE_DUPLICATE_PROPERTY",
                        "Clinical encryption key backup evidence contains duplicate JSON properties.");
                }

                if (!reader.Read())
                {
                    return ClinicalKeyBackupEvidenceResult.Invalid(
                        "BACKUP_EVIDENCE_MALFORMED_JSON",
                        "Clinical encryption key backup evidence property value is missing.");
                }

                var fieldFailure = ValidatePropertyValue(
                    propertyName,
                    ref reader,
                    expectedTenantId,
                    expectedOperationId,
                    expectedKeyVersion,
                    expectedFingerprint);

                if (fieldFailure is not null)
                {
                    return fieldFailure;
                }
            }

            return ClinicalKeyBackupEvidenceResult.Invalid(
                "BACKUP_EVIDENCE_MALFORMED_JSON",
                "Clinical encryption key backup evidence JSON object is incomplete.");
        }
        catch (JsonException)
        {
            return ClinicalKeyBackupEvidenceResult.Invalid(
                "BACKUP_EVIDENCE_MALFORMED_JSON",
                "Clinical encryption key backup evidence is not valid JSON.");
        }
    }

    private static ClinicalKeyBackupEvidenceResult? ValidatePropertyValue(
        string propertyName,
        ref Utf8JsonReader reader,
        Guid expectedTenantId,
        Guid expectedOperationId,
        uint expectedKeyVersion,
        ReadOnlySpan<byte> expectedFingerprint)
    {
        return propertyName switch
        {
            "schemaVersion" => ValidateSchemaVersion(ref reader),
            "tenantId" => ValidateExpectedUuid(ref reader, expectedTenantId, "BACKUP_EVIDENCE_TENANT_MISMATCH", "Backup evidence tenantId is invalid or does not match."),
            "operationId" => ValidateExpectedUuid(ref reader, expectedOperationId, "BACKUP_EVIDENCE_OPERATION_MISMATCH", "Backup evidence operationId is invalid or does not match."),
            "keyVersion" => ValidateKeyVersion(ref reader, expectedKeyVersion),
            "keyFingerprint" => ValidateKeyFingerprint(ref reader, expectedFingerprint),
            "backupId" => ValidateBackupId(ref reader),
            "encryptedArtifactSha256" => ValidateArtifactSha256(ref reader),
            "restorationVerifiedAtUtc" => ValidateRestorationTimestampUtc(ref reader),
            _ => ClinicalKeyBackupEvidenceResult.Invalid(
                "BACKUP_EVIDENCE_UNKNOWN_PROPERTY",
                "Clinical encryption key backup evidence contains an unpermitted field.")
        };
    }

    private static ClinicalKeyBackupEvidenceResult? ValidateSchemaVersion(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt32(out var version))
        {
            return ClinicalKeyBackupEvidenceResult.Invalid(
                "BACKUP_EVIDENCE_INVALID_SCHEMA",
                "Clinical encryption key backup evidence schemaVersion must be an integer.");
        }

        return version == SupportedSchemaVersion
            ? null
            : ClinicalKeyBackupEvidenceResult.Invalid(
                "BACKUP_EVIDENCE_UNSUPPORTED_SCHEMA",
                "Clinical encryption key backup evidence schemaVersion is not supported.");
    }

    private static ClinicalKeyBackupEvidenceResult? ValidateExpectedUuid(
        ref Utf8JsonReader reader,
        Guid expectedId,
        string reasonCode,
        string safeSummary)
    {
        if (reader.TokenType != JsonTokenType.String)
        {
            return ClinicalKeyBackupEvidenceResult.Invalid(reasonCode, safeSummary);
        }

        var raw = reader.GetString();
        if (string.IsNullOrWhiteSpace(raw)
            || !Guid.TryParseExact(raw, "D", out var parsed)
            || parsed == Guid.Empty
            || parsed != expectedId)
        {
            return ClinicalKeyBackupEvidenceResult.Invalid(reasonCode, safeSummary);
        }

        return null;
    }

    private static ClinicalKeyBackupEvidenceResult? ValidateKeyVersion(ref Utf8JsonReader reader, uint expectedKeyVersion)
    {
        if (reader.TokenType != JsonTokenType.Number
            || !reader.TryGetUInt32(out var parsedVersion)
            || parsedVersion < TenantProvisioningOperation.InitialClinicalEncryptionKeyVersion
            || parsedVersion != expectedKeyVersion)
        {
            return ClinicalKeyBackupEvidenceResult.Invalid(
                "BACKUP_EVIDENCE_KEY_VERSION_MISMATCH",
                "Backup evidence keyVersion is invalid or does not match durable evidence.");
        }

        return null;
    }

    private static ClinicalKeyBackupEvidenceResult? ValidateKeyFingerprint(
        ref Utf8JsonReader reader,
        ReadOnlySpan<byte> expectedFingerprint)
    {
        if (reader.TokenType != JsonTokenType.String)
        {
            return ClinicalKeyBackupEvidenceResult.Invalid(
                "BACKUP_EVIDENCE_FINGERPRINT_MISMATCH",
                "Backup evidence keyFingerprint must be a 64-character SHA-256 hex string.");
        }

        if (!TryDecodeSha256Hex(reader.GetString(), out var decodedBytes)
            || !ClinicalEncryptionKeyFingerprint.AreFingerprintsEqual(decodedBytes, expectedFingerprint))
        {
            return ClinicalKeyBackupEvidenceResult.Invalid(
                "BACKUP_EVIDENCE_FINGERPRINT_MISMATCH",
                "Backup evidence keyFingerprint does not match durable key fingerprint.");
        }

        return null;
    }

    private static ClinicalKeyBackupEvidenceResult? ValidateBackupId(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.String)
        {
            return ClinicalKeyBackupEvidenceResult.Invalid(
                "BACKUP_EVIDENCE_INVALID_BACKUP_ID",
                "Backup evidence backupId must be a non-empty identifier string.");
        }

        var raw = reader.GetString();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return ClinicalKeyBackupEvidenceResult.Invalid(
                "BACKUP_EVIDENCE_INVALID_BACKUP_ID",
                "Backup evidence backupId must be a non-empty identifier string.");
        }

        try
        {
            var sanitized = TenantProvisioningOperation.SanitizeTechnicalReference(raw);
            if (string.IsNullOrWhiteSpace(sanitized)
                || !string.Equals(sanitized, raw, StringComparison.Ordinal))
            {
                return ClinicalKeyBackupEvidenceResult.Invalid(
                    "BACKUP_EVIDENCE_INVALID_BACKUP_ID",
                    "Backup evidence backupId contains disallowed characters or formatting.");
            }
        }
        catch (ArgumentException)
        {
            return ClinicalKeyBackupEvidenceResult.Invalid(
                "BACKUP_EVIDENCE_INVALID_BACKUP_ID",
                "Backup evidence backupId exceeds maximum length or contains disallowed characters.");
        }

        return null;
    }

    private static ClinicalKeyBackupEvidenceResult? ValidateArtifactSha256(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.String
            || !TryDecodeSha256Hex(reader.GetString(), out _))
        {
            return ClinicalKeyBackupEvidenceResult.Invalid(
                "BACKUP_EVIDENCE_INVALID_ARTIFACT_HASH",
                "Backup evidence encryptedArtifactSha256 must be a valid 64-character SHA-256 hex string.");
        }

        return null;
    }

    private static ClinicalKeyBackupEvidenceResult? ValidateRestorationTimestampUtc(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.String)
        {
            return ClinicalKeyBackupEvidenceResult.Invalid(
                "BACKUP_EVIDENCE_INVALID_TIMESTAMP",
                "Backup evidence restorationVerifiedAtUtc must be a valid ISO-8601 UTC timestamp.");
        }

        var raw = reader.GetString();
        if (string.IsNullOrWhiteSpace(raw) || !HasExplicitUtcSuffix(raw))
        {
            return ClinicalKeyBackupEvidenceResult.Invalid(
                "BACKUP_EVIDENCE_INVALID_TIMESTAMP",
                "Backup evidence restorationVerifiedAtUtc must specify an explicit UTC designator.");
        }

        if (!DateTimeOffset.TryParse(
                raw,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var parsed)
            || parsed.Offset != TimeSpan.Zero
            || parsed < MinRestorationTimestampUtc)
        {
            return ClinicalKeyBackupEvidenceResult.Invalid(
                "BACKUP_EVIDENCE_INVALID_TIMESTAMP",
                "Backup evidence restorationVerifiedAtUtc is invalid or out of acceptable UTC range.");
        }

        return null;
    }

    private static bool TryDecodeSha256Hex(string? hex, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrEmpty(hex) || hex.Length != 64)
        {
            return false;
        }

        try
        {
            bytes = Convert.FromHexString(hex);
            return bytes.Length == TenantProvisioningOperation.ClinicalEncryptionKeyFingerprintLength;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static bool HasExplicitUtcSuffix(string value) =>
        value.EndsWith('Z')
        || value.EndsWith('z')
        || value.EndsWith("+00:00", StringComparison.Ordinal)
        || value.EndsWith("-00:00", StringComparison.Ordinal);
}
