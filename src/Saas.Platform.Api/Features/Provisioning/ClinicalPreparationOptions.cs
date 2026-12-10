using System.Text;
using Saas.Platform.Api.Domain;

namespace Saas.Platform.Api.Features.Provisioning;

/// <summary>
/// Configuración controlada para el adaptador gRPC TLS de <c>ClinicalPreparation</c>
/// y la distribución del Secret Opaque de claves AES-256-GCM (PLAT-05C).
/// </summary>
public sealed class ClinicalPreparationOptions
{
    public const string SectionName = "ClinicalPreparation";
    public const int MinimumServiceKeyBytes = 16;

    public bool Enabled { get; set; }

    public string GrpcAddress { get; set; } = string.Empty;

    public string InternalServiceKey { get; set; } = string.Empty;

    public string ServerCaCertificatePath { get; set; } = string.Empty;

    public int DeadlineSeconds { get; set; } = 60;

    public int KeyDistributionMaxConcurrencyRetries { get; set; } = 5;

    public string BackupEvidenceDirectory { get; set; } = string.Empty;

    public bool AutoBackupEvidenceEnabled { get; set; }

    public ServiceDistributionSecretOptions EncryptionKeySecret { get; set; } = new();

    public TimeSpan Deadline => TimeSpan.FromSeconds(DeadlineSeconds);

    public void Validate(CloudNativePgOptions cnpgOptions)
    {
        ArgumentNullException.ThrowIfNull(cnpgOptions);

        if (DeadlineSeconds is < 1 or > 300)
        {
            throw new InvalidOperationException(
                "ClinicalPreparation:DeadlineSeconds must be between 1 and 300.");
        }

        if (KeyDistributionMaxConcurrencyRetries is < 1 or > 10)
        {
            throw new InvalidOperationException(
                "ClinicalPreparation:KeyDistributionMaxConcurrencyRetries must be between 1 and 10.");
        }

        if (!Enabled)
        {
            return;
        }

        if (!Uri.TryCreate(GrpcAddress, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "ClinicalPreparation:GrpcAddress must be an absolute https:// URI (plaintext transport fallback is prohibited).");
        }

        if (string.IsNullOrWhiteSpace(InternalServiceKey)
            || Encoding.UTF8.GetByteCount(InternalServiceKey) < MinimumServiceKeyBytes)
        {
            throw new InvalidOperationException(
                $"ClinicalPreparation:InternalServiceKey must be at least {MinimumServiceKeyBytes} UTF-8 bytes when enabled.");
        }

        if (!string.IsNullOrWhiteSpace(ServerCaCertificatePath)
            && ServerCaCertificatePath.Contains("..", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "ClinicalPreparation:ServerCaCertificatePath must not contain parent directory traversal segments.");
        }

        ValidateBackupEvidenceDirectory();

        EncryptionKeySecret ??= new ServiceDistributionSecretOptions();
        ValidateEncryptionKeySecret(cnpgOptions);
    }

    private void ValidateBackupEvidenceDirectory()
    {
        if (string.IsNullOrWhiteSpace(BackupEvidenceDirectory))
        {
            throw new InvalidOperationException(
                "ClinicalPreparation:BackupEvidenceDirectory must be configured when ClinicalPreparation is enabled.");
        }

        if (BackupEvidenceDirectory.Contains("..", StringComparison.Ordinal)
            || AdministrativeValidation.ContainsControlCharacters(BackupEvidenceDirectory))
        {
            throw new InvalidOperationException(
                "ClinicalPreparation:BackupEvidenceDirectory contains invalid path traversal or control characters.");
        }
    }

    private void ValidateEncryptionKeySecret(CloudNativePgOptions cnpgOptions)
    {
        if (!CloudNativePgOptions.IsValidDns1123Label(EncryptionKeySecret.Namespace))
        {
            throw new InvalidOperationException(
                "ClinicalPreparation:EncryptionKeySecret:Namespace must be a valid Kubernetes namespace name.");
        }

        if (!CloudNativePgOptions.IsValidDns1123Subdomain(EncryptionKeySecret.Name))
        {
            throw new InvalidOperationException(
                "ClinicalPreparation:EncryptionKeySecret:Name must be a valid Kubernetes Secret name.");
        }

        if (string.Equals(EncryptionKeySecret.Namespace, cnpgOptions.Namespace, StringComparison.Ordinal)
            && EncryptionKeySecret.Name.StartsWith("pg-auth-", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "ClinicalPreparation:EncryptionKeySecret must be independent from CNPG DatabaseRole authentication Secrets.");
        }

        var dbOptions = cnpgOptions.ServiceDatabases;
        if (MatchesSecret(EncryptionKeySecret, dbOptions.ClinicalDistributionSecret)
            || MatchesSecret(EncryptionKeySecret, dbOptions.IdentityDistributionSecret)
            || dbOptions.PreparationProviders.Values.Any(provider => MatchesSecret(EncryptionKeySecret, provider.DistributionSecret)))
        {
            throw new InvalidOperationException(
                "ClinicalPreparation:EncryptionKeySecret must be independent from PostgreSQL connection distribution Secrets.");
        }
    }

    private static bool MatchesSecret(ServiceDistributionSecretOptions left, ServiceDistributionSecretOptions right)
        => !string.IsNullOrWhiteSpace(right.Namespace)
            && !string.IsNullOrWhiteSpace(right.Name)
            && string.Equals(left.Namespace, right.Namespace, StringComparison.Ordinal)
            && string.Equals(left.Name, right.Name, StringComparison.Ordinal);
}
