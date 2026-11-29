using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Saas.Platform.Api.Features.Provisioning;

/// <summary>
/// Utilidades criptográficas canónicas para generación de claves AES-256-GCM por tenant
/// y cálculo de huella SHA-256 sobre material binario crudo (PLAT-05C).
/// </summary>
internal static class ClinicalEncryptionKeyFingerprint
{
    public const int RawKeyByteLength = 32;
    public const int FingerprintByteLength = 32;
    public const uint InitialKeyVersion = 1u;
    public const string EncryptionKeyPurposeLabelValue = "tenant-encryption-keys";

    private static readonly byte[] DomainPrefixBytes =
        Encoding.UTF8.GetBytes("vital:clinical:tenant-key:v1");

    public static byte[] GenerateRawKey()
        => RandomNumberGenerator.GetBytes(RawKeyByteLength);

    public static string EncodeCanonicalBase64(ReadOnlySpan<byte> rawKey)
    {
        if (rawKey.Length != RawKeyByteLength)
        {
            throw new ArgumentException(
                $"AES encryption key must be exactly {RawKeyByteLength} bytes.",
                nameof(rawKey));
        }

        return Convert.ToBase64String(rawKey);
    }

    public static bool TryDecodeCanonicalBase64Key(string? rawBase64, out byte[] rawKey)
    {
        rawKey = [];
        if (string.IsNullOrEmpty(rawBase64) || !string.Equals(rawBase64, rawBase64.Trim(), StringComparison.Ordinal))
        {
            return false;
        }

        byte[] decoded;
        try
        {
            decoded = Convert.FromBase64String(rawBase64);
        }
        catch (FormatException)
        {
            return false;
        }

        if (decoded.Length != RawKeyByteLength)
        {
            CryptographicOperations.ZeroMemory(decoded);
            return false;
        }

        if (!string.Equals(Convert.ToBase64String(decoded), rawBase64, StringComparison.Ordinal))
        {
            CryptographicOperations.ZeroMemory(decoded);
            return false;
        }

        rawKey = decoded;
        return true;
    }

    public static byte[] Compute(Guid tenantId, uint keyVersion, ReadOnlySpan<byte> rawKey)
    {
        if (tenantId == Guid.Empty)
        {
            throw new ArgumentException("TenantId must be a non-empty UUID.", nameof(tenantId));
        }

        if (keyVersion < InitialKeyVersion)
        {
            throw new ArgumentOutOfRangeException(
                nameof(keyVersion),
                keyVersion,
                $"Key version must be at least {InitialKeyVersion}.");
        }

        if (rawKey.Length != RawKeyByteLength)
        {
            throw new ArgumentException(
                $"AES encryption key must be exactly {RawKeyByteLength} bytes.",
                nameof(rawKey));
        }

        var tenantBytes = Encoding.UTF8.GetBytes(tenantId.ToString("D").ToLowerInvariant());
        var totalLength = DomainPrefixBytes.Length + 1 + tenantBytes.Length + 1 + sizeof(uint) + RawKeyByteLength;
        var input = new byte[totalLength];

        try
        {
            var offset = 0;
            DomainPrefixBytes.CopyTo(input.AsSpan(offset));
            offset += DomainPrefixBytes.Length;

            input[offset++] = 0x00;

            tenantBytes.CopyTo(input.AsSpan(offset));
            offset += tenantBytes.Length;

            input[offset++] = 0x00;

            BinaryPrimitives.WriteUInt32BigEndian(input.AsSpan(offset, sizeof(uint)), keyVersion);
            offset += sizeof(uint);

            rawKey.CopyTo(input.AsSpan(offset));

            return SHA256.HashData(input);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(input);
        }
    }

    public static bool AreFingerprintsEqual(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
        => left.Length == FingerprintByteLength
            && right.Length == FingerprintByteLength
            && CryptographicOperations.FixedTimeEquals(left, right);

    public static string BuildSecretEntryKey(Guid tenantId, uint keyVersion)
        => $"{tenantId:D}.v{keyVersion}.key";

    public static bool HasAnyTenantKeyEntry(IReadOnlyDictionary<string, string> data, Guid tenantId)
    {
        var prefix = $"{tenantId:D}.v";
        foreach (var key in data.Keys)
        {
            if (key.StartsWith(prefix, StringComparison.Ordinal)
                && key.EndsWith(".key", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
