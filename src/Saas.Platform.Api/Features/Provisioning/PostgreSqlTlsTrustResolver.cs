using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Npgsql;

namespace Saas.Platform.Api.Features.Provisioning;

internal sealed record PostgreSqlTlsTrustResolution(
    bool IsValid,
    SslMode SslMode,
    string? CaCertificatePath = null,
    bool UsedLegacyException = false,
    string? ErrorCode = null,
    string? ErrorSummary = null)
{
    public static PostgreSqlTlsTrustResolution Valid(string caCertificatePath, bool usedLegacyException)
        => new(true, SslMode.VerifyFull, caCertificatePath, usedLegacyException);

    public static PostgreSqlTlsTrustResolution Invalid(string errorCode, string errorSummary)
        => new(false, SslMode.VerifyFull, ErrorCode: errorCode, ErrorSummary: errorSummary);
}

/// <summary>
/// Resuelve la autoridad certificadora pública autorizada para conexiones PostgreSQL con <c>VerifyFull</c> (PC-D08).
/// Nunca permite degradación a <c>Require</c> o <c>Disable</c>.
/// </summary>
internal static class PostgreSqlTlsTrustResolver
{
    public static PostgreSqlTlsTrustResolution ResolveForTenant(
        Guid tenantId,
        string writeHost,
        PostgreSqlTlsTrustOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (tenantId == Guid.Empty || string.IsNullOrWhiteSpace(writeHost))
        {
            return PostgreSqlTlsTrustResolution.Invalid(
                "PG_TLS_CONFIGURATION_INVALID",
                "Tenant identifier and target PostgreSQL host are required for TLS trust resolution.");
        }

        try
        {
            options.Validate();
        }
        catch (InvalidOperationException)
        {
            return PostgreSqlTlsTrustResolution.Invalid(
                "PG_TLS_CONFIGURATION_INVALID",
                "PostgreSQL TLS trust configuration is invalid or incomplete.");
        }

        var useLegacy = options.MatchesLegacyException(tenantId, writeHost);
        var caFileName = useLegacy
            ? options.LegacyLabException.CaFileName.Trim()
            : options.CommonCaFileName.Trim();

        var fullPath = Path.Combine(options.TrustDirectory.Trim(), caFileName);
        if (!TryValidateCertificateFile(fullPath, out var errorSummary))
        {
            return PostgreSqlTlsTrustResolution.Invalid(
                "PG_TLS_CONFIGURATION_INVALID",
                errorSummary);
        }

        return PostgreSqlTlsTrustResolution.Valid(fullPath, useLegacy);
    }

    private static bool TryValidateCertificateFile(string fullPath, out string errorSummary)
    {
        try
        {
            var certificates = new X509Certificate2Collection();
            certificates.ImportFromPemFile(fullPath);

            if (certificates.Count == 0)
            {
                errorSummary = "Configured PostgreSQL CA certificate file does not contain any X.509 certificates.";
                return false;
            }

            errorSummary = string.Empty;
            return true;
        }
        catch (FileNotFoundException)
        {
            errorSummary = "Configured PostgreSQL CA certificate file was not found.";
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            errorSummary = "Configured PostgreSQL TLS trust directory was not found.";
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            errorSummary = "Access denied reading configured PostgreSQL CA certificate file.";
            return false;
        }
        catch (CryptographicException)
        {
            errorSummary = "Configured PostgreSQL CA certificate file contains invalid PEM/X.509 material.";
            return false;
        }
        catch (IOException)
        {
            errorSummary = "I/O failure reading configured PostgreSQL CA certificate file.";
            return false;
        }
        catch (Exception)
        {
            errorSummary = "Unexpected error validating configured PostgreSQL CA certificate file.";
            return false;
        }
    }
}
