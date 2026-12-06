using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;

namespace Saas.Platform.Api.Features.Tenants.GetTenantAccessState;

/// <summary>
/// Credencial independiente de un consumidor autorizado del servidor gRPC interno.
/// </summary>
public sealed class InternalGrpcConsumerOptions
{
    public string ServiceKey { get; set; } = string.Empty;
}

/// <summary>
/// Configuración del servidor gRPC interno de Platform (<c>TenantAccessService</c>).
/// Permanece deshabilitado por defecto. Cuando se habilita exige TLS (certificado y clave PEM externos)
/// y una colección explícita de consumidores autorizados, cada uno con su credencial.
/// </summary>
public sealed class InternalGrpcOptions
{
    public const string SectionName = "InternalGrpc";
    public const string HeaderName = "x-internal-service-key";
    public const string IdentityConsumerId = "Identity";
    public const string ClinicalConsumerId = "Clinical";
    public const string BillingConsumerId = "Billing";
    public const string AgendaConsumerId = "Agenda";
    public const string DocumentsConsumerId = "Documents";
    public const string PrescriptionConsumerId = "Prescription";
    public const int DefaultHttpPort = 8080;
    public const int DefaultGrpcPort = 8092;

    private const string LegacyGlobalKeySetting = "InternalServiceKey";
    private const string ConsumersSetting = "Consumers";
    private const string ConsumerServiceKeySetting = "ServiceKey";

    private static readonly string[] AuthorizedConsumerIds =
        [IdentityConsumerId, ClinicalConsumerId, BillingConsumerId, AgendaConsumerId, DocumentsConsumerId, PrescriptionConsumerId];

    public bool Enabled { get; set; }

    public int Port { get; set; } = DefaultGrpcPort;

    public string ServerCertificatePath { get; set; } = string.Empty;

    public string ServerPrivateKeyPath { get; set; } = string.Empty;

    public Dictionary<string, InternalGrpcConsumerOptions> Consumers { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Se detectó la antigua credencial global <c>InternalGrpc:InternalServiceKey</c>.</summary>
    internal bool LegacyGlobalKeyConfigured { get; private set; }

    /// <summary>Claves de configuración de consumidor no reconocidas (p. ej. errores tipográficos).</summary>
    internal IReadOnlyList<string> UnrecognizedConsumerSettings { get; private set; } = [];

    public static InternalGrpcOptions FromConfiguration(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var section = configuration.GetSection(SectionName);
        var options = new InternalGrpcOptions();
        section.Bind(options);

        options.LegacyGlobalKeyConfigured = section.GetSection(LegacyGlobalKeySetting).Exists();
        options.UnrecognizedConsumerSettings = section.GetSection(ConsumersSetting)
            .GetChildren()
            .SelectMany(consumer => consumer.GetChildren()
                .Where(setting => !string.Equals(setting.Key, ConsumerServiceKeySetting, StringComparison.Ordinal))
                .Select(setting => $"{consumer.Key}:{setting.Key}"))
            .ToArray();

        return options;
    }

    public void ValidateWhenEnabled(int httpPort)
    {
        if (!Enabled)
        {
            return;
        }

        ValidatePort(httpPort);
        ValidateTlsPaths();
        ValidateConsumers();
    }

    private void ValidatePort(int httpPort)
    {
        if (Port is < 1 or > 65535)
        {
            throw new InvalidOperationException(
                $"InternalGrpc:Port must be between 1 and 65535 (received {Port}).");
        }

        if (Port == httpPort)
        {
            throw new InvalidOperationException(
                $"InternalGrpc:Port ({Port}) must be separated from HTTP port ({httpPort}).");
        }
    }

    private void ValidateTlsPaths()
    {
        if (string.IsNullOrWhiteSpace(ServerCertificatePath))
        {
            throw new InvalidOperationException(
                "InternalGrpc:ServerCertificatePath is required when InternalGrpc:Enabled is true (TLS is mandatory).");
        }

        if (string.IsNullOrWhiteSpace(ServerPrivateKeyPath))
        {
            throw new InvalidOperationException(
                "InternalGrpc:ServerPrivateKeyPath is required when InternalGrpc:Enabled is true (TLS is mandatory).");
        }
    }

    private void ValidateConsumers()
    {
        if (LegacyGlobalKeyConfigured)
        {
            throw new InvalidOperationException(
                "InternalGrpc:InternalServiceKey is no longer supported. Configure an independent credential per consumer " +
                $"with InternalGrpc:{ConsumersSetting}:<{string.Join('|', AuthorizedConsumerIds)}>:{ConsumerServiceKeySetting}.");
        }

        if (UnrecognizedConsumerSettings.Count > 0)
        {
            throw new InvalidOperationException(
                $"InternalGrpc:{ConsumersSetting} contains unrecognized consumer settings; only '{ConsumerServiceKeySetting}' is supported.");
        }

        if (Consumers.Count == 0)
        {
            throw new InvalidOperationException(
                $"InternalGrpc:{ConsumersSetting} must define at least one authorized consumer ({string.Join(", ", AuthorizedConsumerIds)}).");
        }

        foreach (var (consumerId, consumer) in Consumers)
        {
            ValidateConsumer(consumerId, consumer);
        }

        ValidateCredentialsAreIndependent();
    }

    private static void ValidateConsumer(string consumerId, InternalGrpcConsumerOptions? consumer)
    {
        if (!AuthorizedConsumerIds.Contains(consumerId, StringComparer.Ordinal))
        {
            throw new InvalidOperationException(
                $"InternalGrpc:{ConsumersSetting} contains an unknown or ambiguous consumer identifier; allowed identifiers are exactly: {string.Join(", ", AuthorizedConsumerIds)}.");
        }

        if (!InternalGrpcCredentialFormat.TryValidate(consumer?.ServiceKey, out var failureReason))
        {
            throw new InvalidOperationException(
                $"InternalGrpc:{ConsumersSetting}:{consumerId}:{ConsumerServiceKeySetting} is invalid: {failureReason}");
        }
    }

    private void ValidateCredentialsAreIndependent()
    {
        var fingerprints = Consumers
            .Select(entry => (entry.Key, Fingerprint: Fingerprint(entry.Value.ServiceKey)))
            .ToArray();

        for (var i = 0; i < fingerprints.Length; i++)
        {
            for (var j = i + 1; j < fingerprints.Length; j++)
            {
                if (CryptographicOperations.FixedTimeEquals(fingerprints[i].Fingerprint, fingerprints[j].Fingerprint))
                {
                    throw new InvalidOperationException(
                        $"InternalGrpc:{ConsumersSetting} consumers '{fingerprints[i].Key}' and '{fingerprints[j].Key}' must use independent credentials.");
                }
            }
        }
    }

    internal static byte[] Fingerprint(string credential) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(credential));
}
