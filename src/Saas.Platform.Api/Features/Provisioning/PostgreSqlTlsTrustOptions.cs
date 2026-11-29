namespace Saas.Platform.Api.Features.Provisioning;

/// <summary>
/// Excepción explícita de laboratorio para el tenant conservado previo a PC-D08,
/// vinculada estrictamente a un <see cref="TenantId"/> y hostname exactos (sin fallback inseguro).
/// </summary>
public sealed class PostgreSqlLegacyTlsExceptionOptions
{
    public const string DefaultLegacyCaFileName = "legacy-lab-ca.crt";

    public bool Enabled { get; set; }

    public Guid? TenantId { get; set; }

    public string ExpectedHost { get; set; } = string.Empty;

    public string CaFileName { get; set; } = DefaultLegacyCaFileName;

    public bool Matches(Guid tenantId, string writeHost)
        => Enabled
            && TenantId.HasValue
            && TenantId.Value != Guid.Empty
            && TenantId.Value == tenantId
            && !string.IsNullOrWhiteSpace(ExpectedHost)
            && !string.IsNullOrWhiteSpace(writeHost)
            && string.Equals(ExpectedHost.Trim(), writeHost.Trim(), StringComparison.OrdinalIgnoreCase);

    public void Validate(string commonCaFileName)
    {
        if (!PostgreSqlTlsTrustOptions.IsSafeFileName(CaFileName))
        {
            throw new InvalidOperationException(
                "CloudNativePg:ServiceDatabases:TlsTrust:LegacyLabException:CaFileName must be a simple certificate file name.");
        }

        if (!Enabled)
        {
            return;
        }

        if (!TenantId.HasValue || TenantId.Value == Guid.Empty)
        {
            throw new InvalidOperationException(
                "CloudNativePg:ServiceDatabases:TlsTrust:LegacyLabException:TenantId must be a non-empty UUID when enabled.");
        }

        if (string.IsNullOrWhiteSpace(ExpectedHost) || !CloudNativePgOptions.IsValidDns1123Subdomain(ExpectedHost.Trim()))
        {
            throw new InvalidOperationException(
                "CloudNativePg:ServiceDatabases:TlsTrust:LegacyLabException:ExpectedHost must be a valid hostname when enabled.");
        }

        if (string.Equals(CaFileName.Trim(), commonCaFileName.Trim(), StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "CloudNativePg:ServiceDatabases:TlsTrust:LegacyLabException:CaFileName must be distinct from CommonCaFileName.");
        }
    }
}

/// <summary>
/// Configuración pública de confianza TLS (<c>SslMode=VerifyFull</c>) para conexiones PostgreSQL (PC-D08).
/// </summary>
public sealed class PostgreSqlTlsTrustOptions
{
    public const string DefaultTrustDirectory = "/etc/saas/pki/postgresql";
    public const string DefaultCommonCaFileName = "ca.crt";

    public string TrustDirectory { get; set; } = DefaultTrustDirectory;

    public string CommonCaFileName { get; set; } = DefaultCommonCaFileName;

    public PostgreSqlLegacyTlsExceptionOptions LegacyLabException { get; set; } = new();

    public bool MatchesLegacyException(Guid tenantId, string writeHost)
        => LegacyLabException is not null && LegacyLabException.Matches(tenantId, writeHost);

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(TrustDirectory)
            || TrustDirectory.Contains("..", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "CloudNativePg:ServiceDatabases:TlsTrust:TrustDirectory must be a valid directory path without traversal segments.");
        }

        if (!IsSafeFileName(CommonCaFileName))
        {
            throw new InvalidOperationException(
                "CloudNativePg:ServiceDatabases:TlsTrust:CommonCaFileName must be a simple certificate file name.");
        }

        LegacyLabException ??= new PostgreSqlLegacyTlsExceptionOptions();
        LegacyLabException.Validate(CommonCaFileName);
    }

    internal static bool IsSafeFileName(string? fileName)
        => !string.IsNullOrWhiteSpace(fileName)
            && string.Equals(fileName, fileName.Trim(), StringComparison.Ordinal)
            && !fileName.Contains("..", StringComparison.Ordinal)
            && !fileName.Contains('/', StringComparison.Ordinal)
            && !fileName.Contains('\\', StringComparison.Ordinal);
}
