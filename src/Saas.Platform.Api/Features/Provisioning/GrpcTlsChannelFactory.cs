using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Grpc.Net.Client;

namespace Saas.Platform.Api.Features.Provisioning;

/// <summary>
/// Fábrica de canales gRPC con validación TLS estricta del certificado y hostname del servidor,
/// sin fallbacks a transporte inseguro ni omisión de verificación de cadena (PLAT-05C).
/// </summary>
internal static class GrpcTlsChannelFactory
{
    private const string ServerAuthenticationOid = "1.3.6.1.5.5.7.3.1";

    public static GrpcChannel CreateChannel(
        string grpcAddress,
        string? serverCaCertificatePath,
        ILogger logger,
        bool requireSan = false)
    {
        if (!Uri.TryCreate(grpcAddress, UriKind.Absolute, out var address)
            || !string.Equals(address.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("gRPC address must be a valid https:// URI (plaintext transport is prohibited).");
        }

        if (requireSan && string.IsNullOrWhiteSpace(serverCaCertificatePath))
        {
            throw new InvalidOperationException("A configured server CA is required for this gRPC connection.");
        }

        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            EnableMultipleHttp2Connections = false
        };

        if (!string.IsNullOrWhiteSpace(serverCaCertificatePath))
        {
            var customRoots = LoadCaCertificates(serverCaCertificatePath, logger);
            var expectedHost = address.IdnHost;
            handler.SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, certificate, chain, errors) =>
                    ValidateServerCertificate(certificate, chain, errors, customRoots, expectedHost, requireSan)
            };
        }

        return GrpcChannel.ForAddress(address, new GrpcChannelOptions
        {
            HttpHandler = handler,
            DisposeHttpClient = true
        });
    }

    internal static X509Certificate2Collection LoadCaCertificates(string path, ILogger logger)
    {
        var certificates = new X509Certificate2Collection();
        try
        {
            certificates.ImportFromPemFile(path);
        }
        catch (FileNotFoundException)
        {
            logger.LogError("Configured gRPC server CA certificate file was not found.");
            throw new InvalidOperationException("Configured gRPC server CA certificate file was not found.");
        }
        catch (DirectoryNotFoundException)
        {
            logger.LogError("Configured gRPC server CA certificate directory was not found.");
            throw new InvalidOperationException("Configured gRPC server CA certificate directory was not found.");
        }
        catch (UnauthorizedAccessException)
        {
            logger.LogError("Access denied reading configured gRPC server CA certificate file.");
            throw new InvalidOperationException("Access denied reading configured gRPC server CA certificate file.");
        }
        catch (CryptographicException)
        {
            logger.LogError("Configured gRPC server CA certificate file contains invalid cryptographic material.");
            throw new InvalidOperationException("Configured gRPC server CA certificate file is invalid.");
        }
        catch (IOException)
        {
            logger.LogError("I/O error reading configured gRPC server CA certificate file.");
            throw new InvalidOperationException("I/O error reading configured gRPC server CA certificate file.");
        }

        if (certificates.Count == 0)
        {
            throw new InvalidOperationException("Configured gRPC server CA certificate file contains no certificates.");
        }

        return certificates;
    }

    internal static bool ValidateServerCertificate(
        X509Certificate? certificate,
        X509Chain? chain,
        SslPolicyErrors policyErrors,
        X509Certificate2Collection customRoots,
        string expectedHost,
        bool requireSan = false)
    {
        if (certificate is null || string.IsNullOrWhiteSpace(expectedHost))
        {
            return false;
        }

        if ((policyErrors & SslPolicyErrors.RemoteCertificateNotAvailable) != 0)
        {
            return false;
        }

        X509Certificate2? ownedCert = null;
        try
        {
            var cert2 = certificate as X509Certificate2;
            if (cert2 is null)
            {
                ownedCert = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
                cert2 = ownedCert;
            }

            if (!cert2.MatchesHostname(expectedHost, allowWildcards: true, allowCommonName: !requireSan))
            {
                return false;
            }

            using var customChain = new X509Chain();
            customChain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            customChain.ChainPolicy.CustomTrustStore.AddRange(customRoots);
            customChain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            customChain.ChainPolicy.VerificationFlags = X509VerificationFlags.NoFlag;
            customChain.ChainPolicy.ApplicationPolicy.Add(new Oid(ServerAuthenticationOid));

            if (chain is not null)
            {
                foreach (var element in chain.ChainElements)
                {
                    customChain.ChainPolicy.ExtraStore.Add(element.Certificate);
                }
            }

            return customChain.Build(cert2);
        }
        finally
        {
            ownedCert?.Dispose();
        }
    }
}
