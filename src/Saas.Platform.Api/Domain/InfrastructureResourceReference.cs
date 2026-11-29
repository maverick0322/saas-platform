using System.Text.RegularExpressions;

namespace Saas.Platform.Api.Domain;

/// <summary>
/// Reglas estructurales unificadas para referencias técnicas de infraestructura
/// (<c>namespace/cluster@uid</c>), reutilizadas por el dominio de activación y el adaptador CloudNativePG
/// sin introducir acoplamiento desde el dominio hacia la infraestructura.
/// </summary>
internal static partial class InfrastructureResourceReference
{
    public static bool IsValid(string? technicalReference) =>
        TryParse(technicalReference, out _, out _, out _);

    public static bool TryBuild(
        string? @namespace,
        string? clusterName,
        string? uid,
        out string technicalReference)
    {
        technicalReference = string.Empty;

        if (string.IsNullOrWhiteSpace(@namespace)
            || string.IsNullOrWhiteSpace(clusterName)
            || string.IsNullOrWhiteSpace(uid))
        {
            return false;
        }

        return TryAssembleValidated(
            @namespace.Trim(),
            clusterName.Trim(),
            uid.Trim(),
            out technicalReference);
    }

    public static bool TryParse(
        string? technicalReference,
        out string @namespace,
        out string clusterName,
        out string uid)
    {
        @namespace = string.Empty;
        clusterName = string.Empty;
        uid = string.Empty;

        if (string.IsNullOrWhiteSpace(technicalReference)
            || ContainsWhitespace(technicalReference)
            || technicalReference.Length > TenantProvisioningOperation.TechnicalReferenceMaxLength)
        {
            return false;
        }

        var slashIndex = technicalReference.IndexOf('/', StringComparison.Ordinal);
        if (slashIndex <= 0)
        {
            return false;
        }

        var atIndex = technicalReference.IndexOf('@', slashIndex + 1);
        if (atIndex <= slashIndex + 1 || atIndex >= technicalReference.Length - 1)
        {
            return false;
        }

        // Prohibir separadores adicionales que volverían ambigua la referencia.
        if (technicalReference.IndexOf('/', slashIndex + 1) >= 0
            || technicalReference.IndexOf('@', atIndex + 1) >= 0)
        {
            return false;
        }

        var parsedNs = technicalReference[..slashIndex];
        var parsedName = technicalReference[(slashIndex + 1)..atIndex];
        var parsedUid = technicalReference[(atIndex + 1)..];

        if (!TryAssembleValidated(parsedNs, parsedName, parsedUid, out var rebuilt)
            || !string.Equals(rebuilt, technicalReference, StringComparison.Ordinal))
        {
            return false;
        }

        @namespace = parsedNs;
        clusterName = parsedName;
        uid = parsedUid;
        return true;
    }

    private static bool TryAssembleValidated(
        string @namespace,
        string clusterName,
        string uid,
        out string technicalReference)
    {
        technicalReference = string.Empty;

        if (!Dns1123LabelRegex().IsMatch(@namespace)
            || !Dns1123LabelRegex().IsMatch(clusterName)
            || !UidTokenRegex().IsMatch(uid))
        {
            return false;
        }

        var candidate = $"{@namespace}/{clusterName}@{uid}";
        if (candidate.Length > TenantProvisioningOperation.TechnicalReferenceMaxLength)
        {
            return false;
        }

        try
        {
            var sanitized = TenantProvisioningOperation.SanitizeTechnicalReference(candidate);
            if (!string.Equals(sanitized, candidate, StringComparison.Ordinal))
            {
                return false;
            }
        }
        catch (ArgumentException)
        {
            return false;
        }

        technicalReference = candidate;
        return true;
    }

    private static bool ContainsWhitespace(string value)
    {
        foreach (var ch in value)
        {
            if (char.IsWhiteSpace(ch))
            {
                return true;
            }
        }

        return false;
    }

    [GeneratedRegex("^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$", RegexOptions.CultureInvariant)]
    private static partial Regex Dns1123LabelRegex();

    [GeneratedRegex("^[A-Za-z0-9._-]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex UidTokenRegex();
}
