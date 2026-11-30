using System.Security.Cryptography;
using System.Text;

namespace Saas.Platform.Api.Features.Tenants.GetTenantAccessState;

/// <summary>
/// Autentica al consumidor interno por posesión de su credencial. El consumidor se determina por la credencial
/// reconocida, no por un nombre enviado por el cliente. Solo se conservan huellas SHA-256 de longitud fija
/// y la comparación recorre siempre todos los consumidores sin retorno anticipado.
/// </summary>
internal sealed class InternalGrpcConsumerAuthenticator
{
    private readonly (string ConsumerId, byte[] Fingerprint)[] _consumers;

    private InternalGrpcConsumerAuthenticator((string ConsumerId, byte[] Fingerprint)[] consumers) =>
        _consumers = consumers;

    public static InternalGrpcConsumerAuthenticator Create(InternalGrpcOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var consumers = options.Consumers
            .OrderBy(entry => entry.Key, StringComparer.Ordinal)
            .Select(entry => (entry.Key, InternalGrpcOptions.Fingerprint(entry.Value.ServiceKey)))
            .ToArray();

        return new InternalGrpcConsumerAuthenticator(consumers);
    }

    /// <summary>Devuelve el identificador del consumidor autenticado o <c>null</c> si la credencial no es reconocida.</summary>
    public string? Authenticate(string? presentedCredential)
    {
        if (string.IsNullOrEmpty(presentedCredential))
        {
            return null;
        }

        var presentedFingerprint = SHA256.HashData(Encoding.UTF8.GetBytes(presentedCredential));
        var matchedIndex = -1;

        for (var index = 0; index < _consumers.Length; index++)
        {
            if (CryptographicOperations.FixedTimeEquals(_consumers[index].Fingerprint, presentedFingerprint))
            {
                matchedIndex = index;
            }
        }

        return matchedIndex < 0 ? null : _consumers[matchedIndex].ConsumerId;
    }
}
