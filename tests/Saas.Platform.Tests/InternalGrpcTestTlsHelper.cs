using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Grpc.Net.Client;
using Microsoft.Extensions.Logging.Abstractions;
using Saas.Platform.Api.Features.Provisioning;

namespace Saas.Platform.Tests;

internal sealed class InternalGrpcTestPkiBundle : IDisposable
{
    public const string ServerAuthenticationOid = "1.3.6.1.5.5.7.3.1";
    public const string ClientAuthenticationOid = "1.3.6.1.5.5.7.3.2";

    private readonly string _directory;

    private InternalGrpcTestPkiBundle(
        string directory,
        string caCertificatePath,
        string serverCertificatePath,
        string serverPrivateKeyPath)
    {
        _directory = directory;
        CaCertificatePath = caCertificatePath;
        ServerCertificatePath = serverCertificatePath;
        ServerPrivateKeyPath = serverPrivateKeyPath;
    }

    public string CaCertificatePath { get; }

    public string ServerCertificatePath { get; }

    public string ServerPrivateKeyPath { get; }

    public static string GenerateCredential()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        try
        {
            return Base64Url.EncodeToString(bytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    public static InternalGrpcTestPkiBundle Create(
        string sanDnsHost = "localhost",
        bool includeLoopbackIpSan = true,
        bool includeSan = true,
        string ekuOid = ServerAuthenticationOid,
        bool includeEku = true,
        bool serverIsCa = false,
        DateTimeOffset? notBefore = null,
        DateTimeOffset? notAfter = null,
        bool mismatchPrivateKey = false)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"plat-int-01-pki-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);

        var now = DateTimeOffset.UtcNow;
        var effectiveNotBefore = notBefore ?? now.AddDays(-1);
        var effectiveNotAfter = notAfter ?? now.AddDays(15);
        var caNotBefore = (effectiveNotBefore < now ? effectiveNotBefore : now).AddDays(-2);
        var caNotAfter = (effectiveNotAfter > now ? effectiveNotAfter : now).AddDays(30);

        using var caRsa = RSA.Create(2048);
        var caReq = new CertificateRequest("CN=vital-test-internal-grpc-ca", caRsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        caReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        caReq.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        using var caCert = caReq.CreateSelfSigned(caNotBefore, caNotAfter);

        var caPath = Path.Combine(directory, "ca.crt");
        File.WriteAllText(caPath, caCert.ExportCertificatePem());

        using var serverRsa = RSA.Create(2048);
        var serverReq = new CertificateRequest($"CN={sanDnsHost}", serverRsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        serverReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(serverIsCa, false, 0, true));
        serverReq.CertificateExtensions.Add(new X509KeyUsageExtension(
            serverIsCa
                ? X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.DigitalSignature
                : X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment,
            true));

        if (includeEku)
        {
            serverReq.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(ekuOid)], false));
        }

        if (includeSan)
        {
            var san = new SubjectAlternativeNameBuilder();
            san.AddDnsName(sanDnsHost);
            if (includeLoopbackIpSan)
            {
                san.AddIpAddress(IPAddress.Loopback);
            }

            serverReq.CertificateExtensions.Add(san.Build());
        }

        var serial = BitConverter.GetBytes(Random.Shared.NextInt64(1, long.MaxValue));
        using var signedServer = serverReq.Create(caCert, effectiveNotBefore, effectiveNotAfter, serial);

        var serverCertPath = Path.Combine(directory, "tls.crt");
        File.WriteAllText(serverCertPath, signedServer.ExportCertificatePem());

        var serverKeyPath = Path.Combine(directory, "tls.key");
        if (mismatchPrivateKey)
        {
            using var otherRsa = RSA.Create(2048);
            File.WriteAllText(serverKeyPath, otherRsa.ExportPkcs8PrivateKeyPem());
        }
        else
        {
            File.WriteAllText(serverKeyPath, serverRsa.ExportPkcs8PrivateKeyPem());
        }

        return new InternalGrpcTestPkiBundle(directory, caPath, serverCertPath, serverKeyPath);
    }

    public GrpcChannel CreateTrustedChannel(int grpcPort, string host = "localhost") =>
        GrpcTlsChannelFactory.CreateChannel(
            $"https://{host}:{grpcPort}",
            CaCertificatePath,
            NullLogger.Instance);

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }
}
