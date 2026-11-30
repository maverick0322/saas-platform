using System.Buffers.Text;
using System.Security.Cryptography;

namespace Saas.Platform.Api.Features.Tenants.GetTenantAccessState;

/// <summary>
/// Formato canónico de la credencial de consumidor de <c>x-internal-service-key</c>:
/// 32 bytes criptográficamente aleatorios codificados en base64url sin relleno (43 caracteres ASCII,
/// compatibles con metadata gRPC). La validación detecta formato malformado y valores trivialmente
/// patrón (p. ej. un solo byte repetido); no puede demostrar entropía, que depende de cómo se genere el valor.
/// No normaliza el valor recibido: espacios, saltos de línea o relleno invalidan la credencial.
/// </summary>
internal static class InternalGrpcCredentialFormat
{
    public const int SecretByteLength = 32;
    public const int EncodedLength = 43;
    private const int MinimumDistinctByteValues = 16;

    public static bool TryValidate(string? credential, out string failureReason)
    {
        if (string.IsNullOrEmpty(credential))
        {
            failureReason = "must not be empty.";
            return false;
        }

        if (credential.Length != EncodedLength)
        {
            failureReason = $"must be exactly {EncodedLength} base64url characters (32 random bytes, no padding or whitespace).";
            return false;
        }

        var decoded = new byte[SecretByteLength];
        try
        {
            if (!Base64Url.TryDecodeFromChars(credential, decoded, out var written) || written != SecretByteLength)
            {
                failureReason = "must be a base64url-encoded 32-byte value.";
                return false;
            }

            if (!string.Equals(Base64Url.EncodeToString(decoded), credential, StringComparison.Ordinal))
            {
                failureReason = "must use the canonical base64url encoding.";
                return false;
            }

            if (decoded.Distinct().Count() < MinimumDistinctByteValues)
            {
                failureReason = "does not look like random 32-byte material.";
                return false;
            }

            failureReason = string.Empty;
            return true;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(decoded);
        }
    }
}
