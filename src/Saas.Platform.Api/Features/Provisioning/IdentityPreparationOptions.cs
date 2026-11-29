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

    public bool AllowCleartextHttp2 { get; set; }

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

        if (!Uri.TryCreate(GrpcAddress, UriKind.Absolute, out var uri))
        {
            throw new InvalidOperationException(
                "IdentityPreparation:GrpcAddress must be a valid absolute URI when enabled.");
        }

        var isHttps = string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        var isHttp = string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase);

        if (!isHttps && !(isHttp && AllowCleartextHttp2))
        {
            throw new InvalidOperationException(
                "IdentityPreparation:GrpcAddress must use https:// unless AllowCleartextHttp2=true is explicitly configured for h2c.");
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
