using System.Text;

namespace Saas.Platform.Api.Features.Provisioning;

/// <summary>
/// Configuración controlada para el adaptador gRPC de <c>IdentityPreparation</c> (PLAT-05C).
/// </summary>
public sealed class IdentityPreparationOptions
{
    public const string SectionName = "IdentityPreparation";
    public const int MinimumServiceKeyBytes = 16;

    public bool Enabled { get; set; }

    public string GrpcAddress { get; set; } = string.Empty;

    public string InternalServiceKey { get; set; } = string.Empty;

    public string ServerCaCertificatePath { get; set; } = string.Empty;

    public int DeadlineSeconds { get; set; } = 5;

    public TimeSpan Deadline => TimeSpan.FromSeconds(DeadlineSeconds);

    public void Validate()
    {
        if (DeadlineSeconds is < 1 or > 120)
        {
            throw new InvalidOperationException(
                "IdentityPreparation:DeadlineSeconds must be between 1 and 120.");
        }

        if (!Enabled)
        {
            return;
        }

        if (!Uri.TryCreate(GrpcAddress, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "IdentityPreparation:GrpcAddress must be an absolute https:// URI (plaintext transport fallback is prohibited).");
        }

        if (string.IsNullOrWhiteSpace(InternalServiceKey)
            || Encoding.UTF8.GetByteCount(InternalServiceKey) < MinimumServiceKeyBytes)
        {
            throw new InvalidOperationException(
                $"IdentityPreparation:InternalServiceKey must be at least {MinimumServiceKeyBytes} UTF-8 bytes when enabled.");
        }

        if (!string.IsNullOrWhiteSpace(ServerCaCertificatePath)
            && ServerCaCertificatePath.Contains("..", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "IdentityPreparation:ServerCaCertificatePath must not contain parent directory traversal segments.");
        }
    }
}
