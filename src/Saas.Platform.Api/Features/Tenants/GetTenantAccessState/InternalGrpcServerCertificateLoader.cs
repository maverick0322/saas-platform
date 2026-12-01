using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Saas.Platform.Api.Features.Tenants.GetTenantAccessState;

/// <summary>
/// Carga y valida al arranque el certificado de servidor (PEM) del listener gRPC interno.
/// Los certificados y claves operativos los suministra Infraestructura fuera de Git e imágenes.
/// El llamador es propietario del certificado devuelto y debe liberarlo.
/// </summary>
internal static class InternalGrpcServerCertificateLoader
{
    private const string ServerAuthenticationOid = "1.3.6.1.5.5.7.3.1";
    private const string SubjectAlternativeNameOid = "2.5.29.17";

    public static X509Certificate2 Load(InternalGrpcOptions options, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);

        var certificatePath = ResolveReadableFile(options.ServerCertificatePath, "InternalGrpc:ServerCertificatePath");
        var privateKeyPath = ResolveReadableFile(options.ServerPrivateKeyPath, "InternalGrpc:ServerPrivateKeyPath");

        var certificate = CreateCertificate(certificatePath, privateKeyPath);
        try
        {
            ValidateServerSuitability(certificate, timeProvider.GetUtcNow().UtcDateTime);
            return certificate;
        }
        catch
        {
            certificate.Dispose();
            throw;
        }
    }

    private static string ResolveReadableFile(string path, string settingName)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new InvalidOperationException($"{settingName} is required.");
        }

        var fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath))
        {
            throw new InvalidOperationException($"{settingName} does not point to an existing file.");
        }

        try
        {
            using var probe = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        }
        catch (UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"{settingName} is not readable (access denied).");
        }
        catch (IOException)
        {
            throw new InvalidOperationException($"{settingName} could not be read.");
        }

        return fullPath;
    }

    private static X509Certificate2 CreateCertificate(string certificatePath, string privateKeyPath)
    {
        try
        {
            return X509Certificate2.CreateFromPemFile(certificatePath, privateKeyPath);
        }
        catch (CryptographicException)
        {
            throw new InvalidOperationException(
                "InternalGrpc server certificate or private key is invalid or they do not match.");
        }
        catch (ArgumentException)
        {
            throw new InvalidOperationException(
                "InternalGrpc server certificate and private key do not match.");
        }
        catch (IOException)
        {
            throw new InvalidOperationException(
                "InternalGrpc server certificate or private key could not be read.");
        }
    }

    private static void ValidateServerSuitability(X509Certificate2 certificate, DateTime utcNow)
    {
        if (!certificate.HasPrivateKey)
        {
            throw new InvalidOperationException("InternalGrpc server certificate has no usable private key.");
        }

        if (utcNow < certificate.NotBefore.ToUniversalTime())
        {
            throw new InvalidOperationException("InternalGrpc server certificate is not yet valid.");
        }

        if (utcNow > certificate.NotAfter.ToUniversalTime())
        {
            throw new InvalidOperationException("InternalGrpc server certificate has expired.");
        }

        RequireEndEntityCertificate(certificate);
        RequireServerAuthenticationUsage(certificate);
        RequireSubjectAlternativeName(certificate);
    }

    private static void RequireEndEntityCertificate(X509Certificate2 certificate)
    {
        var basicConstraints = certificate.Extensions.OfType<X509BasicConstraintsExtension>().FirstOrDefault();
        if (basicConstraints?.CertificateAuthority == true)
        {
            throw new InvalidOperationException("InternalGrpc server certificate must be an end-entity certificate, not a CA.");
        }
    }

    private static void RequireServerAuthenticationUsage(X509Certificate2 certificate)
    {
        var keyUsage = certificate.Extensions.OfType<X509KeyUsageExtension>().FirstOrDefault();
        if (keyUsage is not null
            && (keyUsage.KeyUsages & (X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment | X509KeyUsageFlags.KeyAgreement)) == 0)
        {
            throw new InvalidOperationException("InternalGrpc server certificate key usage does not allow TLS server authentication.");
        }

        var enhancedKeyUsage = certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>().FirstOrDefault();
        var allowsServerAuthentication = enhancedKeyUsage is not null
            && enhancedKeyUsage.EnhancedKeyUsages.Cast<Oid>()
                .Any(oid => string.Equals(oid.Value, ServerAuthenticationOid, StringComparison.Ordinal));

        if (!allowsServerAuthentication)
        {
            throw new InvalidOperationException(
                "InternalGrpc server certificate must declare the Server Authentication extended key usage (1.3.6.1.5.5.7.3.1).");
        }
    }

    private static void RequireSubjectAlternativeName(X509Certificate2 certificate)
    {
        var extension = certificate.Extensions
            .Cast<X509Extension>()
            .FirstOrDefault(candidate => string.Equals(candidate.Oid?.Value, SubjectAlternativeNameOid, StringComparison.Ordinal));

        var hasName = false;
        if (extension is not null)
        {
            var san = new X509SubjectAlternativeNameExtension(extension.RawData, extension.Critical);
            hasName = san.EnumerateDnsNames().Any() || san.EnumerateIPAddresses().Any();
        }

        if (!hasName)
        {
            throw new InvalidOperationException(
                "InternalGrpc server certificate must include a Subject Alternative Name (DNS or IP) for server identity validation.");
        }
    }
}
