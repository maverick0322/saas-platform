using System.Text.RegularExpressions;

namespace Saas.Platform.Api.Domain;

/// <summary>
/// Registro administrativo de una clínica (tenant) en el catálogo global de Platform.
/// Toda clínica recién registrada comienza en estado operativo <see cref="TenantOperationalState.PendienteAdmin"/>.
/// </summary>
public sealed partial class Tenant
{
    public const int PublicIdMinLength = 3;
    public const int PublicIdMaxLength = 64;
    public const int NameMinLength = 2;
    public const int NameMaxLength = 150;
    public const int ContactEmailMaxLength = 254;
    public const int OperationalStateMaxLength = 32;
    public const int MinMaxActiveAccounts = 1;

    private Tenant()
    {
    }

    private Tenant(
        Guid id,
        string publicId,
        string name,
        string contactEmail,
        int? maxActiveAccounts,
        TenantOperationalState operationalState,
        DateTimeOffset createdAtUtc,
        Guid concurrencyStamp)
    {
        Id = id;
        PublicId = publicId;
        Name = name;
        ContactEmail = contactEmail;
        MaxActiveAccounts = maxActiveAccounts;
        OperationalState = operationalState;
        CreatedAtUtc = createdAtUtc;
        UpdatedAtUtc = createdAtUtc;
        ConcurrencyStamp = concurrencyStamp;
    }

    public Guid Id { get; private set; }

    public string PublicId { get; private set; } = string.Empty;

    public string Name { get; private set; } = string.Empty;

    public string ContactEmail { get; private set; } = string.Empty;

    public int? MaxActiveAccounts { get; private set; }

    public TenantOperationalState OperationalState { get; private set; } = TenantOperationalState.PendienteAdmin;

    public bool MayAuthenticate => OperationalState == TenantOperationalState.Activa;

    public DateTimeOffset CreatedAtUtc { get; private set; }

    public DateTimeOffset UpdatedAtUtc { get; private set; }

    public Guid ConcurrencyStamp { get; private set; }

    public static bool TryRegister(
        string? publicId,
        string? name,
        string? contactEmail,
        int? maxActiveAccounts,
        DateTimeOffset createdAtUtc,
        out Tenant? tenant,
        out IReadOnlyList<TenantValidationError> errors)
    {
        var validationErrors = new List<TenantValidationError>();

        var normalizedPublicId = NormalizePublicId(publicId);
        if (string.IsNullOrEmpty(normalizedPublicId))
        {
            validationErrors.Add(new TenantValidationError(
                nameof(PublicId),
                "required",
                "PublicId is required."));
        }
        else if (normalizedPublicId.Length < PublicIdMinLength || normalizedPublicId.Length > PublicIdMaxLength)
        {
            validationErrors.Add(new TenantValidationError(
                nameof(PublicId),
                "length",
                $"PublicId must be between {PublicIdMinLength} and {PublicIdMaxLength} characters."));
        }
        else if (!PublicIdRegex().IsMatch(normalizedPublicId))
        {
            validationErrors.Add(new TenantValidationError(
                nameof(PublicId),
                "format",
                "PublicId must use lowercase ASCII letters, digits, and single internal hyphens (without dots or spaces)."));
        }

        var normalizedName = AdministrativeValidation.ValidatePersonOrEntityName(
            name,
            nameof(Name),
            "Name",
            NameMinLength,
            NameMaxLength,
            validationErrors);

        var normalizedEmail = AdministrativeValidation.ValidateEmail(
            contactEmail,
            nameof(ContactEmail),
            "ContactEmail",
            ContactEmailMaxLength,
            validationErrors);

        if (maxActiveAccounts is null)
        {
            validationErrors.Add(new TenantValidationError(
                nameof(MaxActiveAccounts),
                "required",
                "MaxActiveAccounts is required."));
        }
        else if (maxActiveAccounts < MinMaxActiveAccounts)
        {
            validationErrors.Add(new TenantValidationError(
                nameof(MaxActiveAccounts),
                "range",
                $"MaxActiveAccounts must be at least {MinMaxActiveAccounts}."));
        }

        if (validationErrors.Count > 0)
        {
            tenant = null;
            errors = validationErrors;
            return false;
        }

        var utcNow = createdAtUtc.ToUniversalTime();
        tenant = new Tenant(
            id: Guid.CreateVersion7(utcNow),
            publicId: normalizedPublicId,
            name: normalizedName,
            contactEmail: normalizedEmail,
            maxActiveAccounts: maxActiveAccounts,
            operationalState: TenantOperationalState.PendienteAdmin,
            createdAtUtc: utcNow,
            concurrencyStamp: Guid.NewGuid());

        errors = [];
        return true;
    }

    /// <summary>
    /// Evalúa si la clínica cumple todas las condiciones obligatorias para transicionar a ACTIVA (PLAT-05D).
    /// No muta el estado en memoria; la transición efectiva se realiza atómicamente en PostgreSQL.
    /// </summary>
    public bool CanActivate(
        TenantActivationPrerequisites prerequisites,
        out IReadOnlyList<TenantValidationError> unmetRequirements) =>
        ValidateActivationPrerequisites(
            OperationalState,
            MaxActiveAccounts,
            prerequisites,
            out unmetRequirements);

    internal static bool ValidateActivationPrerequisites(
        TenantOperationalState operationalState,
        int? maxActiveAccounts,
        TenantActivationPrerequisites prerequisites,
        out IReadOnlyList<TenantValidationError> unmetRequirements)
    {
        ArgumentNullException.ThrowIfNull(prerequisites);

        var failures = new List<TenantValidationError>();

        ValidateTenantStateAndQuota(operationalState, maxActiveAccounts, failures);
        ValidateExecutionPreconditions(prerequisites, failures);
        ValidateStageAndEvidencePrerequisites(prerequisites, failures);

        unmetRequirements = failures;
        return failures.Count == 0;
    }

    private static void ValidateTenantStateAndQuota(
        TenantOperationalState operationalState,
        int? maxActiveAccounts,
        List<TenantValidationError> failures)
    {
        if (operationalState != TenantOperationalState.PendienteAdmin)
        {
            failures.Add(new TenantValidationError(
                nameof(OperationalState),
                "TENANT_NOT_PENDING_ADMIN",
                $"Tenant must be in '{TenantOperationalStateExtensions.PendienteAdminCode}' state before activation."));
        }

        if (maxActiveAccounts is null or < MinMaxActiveAccounts)
        {
            failures.Add(new TenantValidationError(
                nameof(MaxActiveAccounts),
                "INVALID_TENANT_QUOTA",
                $"A positive {nameof(MaxActiveAccounts)} quota (>= {MinMaxActiveAccounts}) must be configured before activation."));
        }
    }

    private static void ValidateExecutionPreconditions(
        TenantActivationPrerequisites prerequisites,
        List<TenantValidationError> failures)
    {
        if (!prerequisites.RealActivationEnabled)
        {
            failures.Add(new TenantValidationError(
                nameof(TenantActivationPrerequisites.RealActivationEnabled),
                "REAL_ACTIVATION_NOT_ENABLED",
                "Effective tenant activation is disabled by configuration."));
        }

        if (!prerequisites.RealProvisioningAdaptersUsed)
        {
            failures.Add(new TenantValidationError(
                nameof(TenantActivationPrerequisites.RealProvisioningAdaptersUsed),
                "SIMULATED_EVIDENCE_REJECTED",
                "Simulated provisioning evidence cannot activate a tenant."));
        }
    }

    private static void ValidateStageAndEvidencePrerequisites(
        TenantActivationPrerequisites prerequisites,
        List<TenantValidationError> failures)
    {
        if (!prerequisites.TenantDatabaseInstanceReady)
        {
            failures.Add(new TenantValidationError(
                nameof(TenantActivationPrerequisites.TenantDatabaseInstanceReady),
                "INFRASTRUCTURE_STAGE_NOT_CONFIRMED",
                "Dedicated tenant PostgreSQL instance readiness must be confirmed before activation."));
        }

        if (!IsValidInfrastructureReference(prerequisites.InfrastructureResourceRef))
        {
            failures.Add(new TenantValidationError(
                nameof(TenantActivationPrerequisites.InfrastructureResourceRef),
                "INVALID_INFRASTRUCTURE_REF",
                "Valid confirmed InfrastructureResourceRef (namespace/cluster@uid) is required before activation."));
        }

        if (!prerequisites.ServiceDatabasesPrepared)
        {
            failures.Add(new TenantValidationError(
                nameof(TenantActivationPrerequisites.ServiceDatabasesPrepared),
                "SERVICE_DATABASES_STAGE_NOT_CONFIRMED",
                "Required per-service databases and roles must be confirmed before activation."));
        }

        if (!prerequisites.ClinicalPrepared)
        {
            failures.Add(new TenantValidationError(
                nameof(TenantActivationPrerequisites.ClinicalPrepared),
                "CLINICAL_STAGE_NOT_CONFIRMED",
                "Clinical schema migrations and tenant readiness must be confirmed before activation."));
        }

        if (!IsValidTechnicalReference(prerequisites.ClinicalMigrationVersion))
        {
            failures.Add(new TenantValidationError(
                nameof(TenantActivationPrerequisites.ClinicalMigrationVersion),
                "INVALID_CLINICAL_MIGRATION_VERSION",
                "Confirmed ClinicalMigrationVersion is required before activation."));
        }

        if (!HasValidClinicalEncryptionKeyEvidence(
                prerequisites.ClinicalEncryptionKeyVersion,
                prerequisites.ClinicalEncryptionKeyFingerprint))
        {
            failures.Add(new TenantValidationError(
                nameof(TenantActivationPrerequisites.ClinicalEncryptionKeyFingerprint),
                "MISSING_CLINICAL_KEY_EVIDENCE",
                "Confirmed ClinicalEncryptionKeyVersion (>= 1) and 32-byte ClinicalEncryptionKeyFingerprint are required before activation."));
        }

        if (!prerequisites.IdentityInitialAdminReady)
        {
            failures.Add(new TenantValidationError(
                nameof(TenantActivationPrerequisites.IdentityInitialAdminReady),
                "IDENTITY_STAGE_NOT_CONFIRMED",
                "Identity initial clinic administrator provisioning must be confirmed before activation."));
        }

        if (!IsValidNonEmptyUuid(prerequisites.InitialAdminAccountId))
        {
            failures.Add(new TenantValidationError(
                nameof(TenantActivationPrerequisites.InitialAdminAccountId),
                "INVALID_INITIAL_ADMIN_ACCOUNT_ID",
                "Confirmed non-empty UUID InitialAdminAccountId from Identity is required before activation."));
        }
    }

    private static bool IsValidTechnicalReference(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        try
        {
            var sanitized = TenantProvisioningOperation.SanitizeTechnicalReference(value);
            return !string.IsNullOrEmpty(sanitized);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static bool IsValidInfrastructureReference(string? value)
    {
        if (!IsValidTechnicalReference(value))
        {
            return false;
        }

        var trimmed = value!.Trim();
        var slashIndex = trimmed.IndexOf('/', StringComparison.Ordinal);
        if (slashIndex <= 0)
        {
            return false;
        }

        var atIndex = trimmed.IndexOf('@', slashIndex + 1);
        return atIndex > slashIndex + 1 && atIndex < trimmed.Length - 1;
    }

    private static bool HasValidClinicalEncryptionKeyEvidence(uint? version, byte[]? fingerprint)
    {
        if (version is null || version.Value < TenantProvisioningOperation.InitialClinicalEncryptionKeyVersion)
        {
            return false;
        }

        return fingerprint is { Length: TenantProvisioningOperation.ClinicalEncryptionKeyFingerprintLength };
    }

    private static bool IsValidNonEmptyUuid(string? value) =>
        !string.IsNullOrWhiteSpace(value)
        && Guid.TryParse(value.Trim(), out var parsed)
        && parsed != Guid.Empty;

    public void UpdateAdministrativeName(string name, DateTimeOffset updatedAtUtc)
    {
        var normalizedName = AdministrativeValidation.NormalizeName(name);
        if (string.IsNullOrEmpty(normalizedName)
            || normalizedName.Length < NameMinLength
            || normalizedName.Length > NameMaxLength
            || AdministrativeValidation.ContainsControlCharacters(normalizedName))
        {
            throw new ArgumentException(
                $"Name must be between {NameMinLength} and {NameMaxLength} printable characters.",
                nameof(name));
        }

        Name = normalizedName;
        UpdatedAtUtc = updatedAtUtc.ToUniversalTime();
        ConcurrencyStamp = Guid.NewGuid();
    }

    public static string NormalizePublicId(string? value) =>
        value?.Trim().ToLowerInvariant() ?? string.Empty;

    public static bool IsValidPublicIdFormat(string normalizedPublicId) =>
        !string.IsNullOrEmpty(normalizedPublicId)
        && normalizedPublicId.Length >= PublicIdMinLength
        && normalizedPublicId.Length <= PublicIdMaxLength
        && PublicIdRegex().IsMatch(normalizedPublicId);

    [GeneratedRegex("^[a-z0-9]+(?:-[a-z0-9]+)*$", RegexOptions.CultureInvariant)]
    private static partial Regex PublicIdRegex();
}
