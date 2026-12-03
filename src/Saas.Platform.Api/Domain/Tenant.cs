using System.Text.RegularExpressions;

namespace Saas.Platform.Api.Domain;

public enum TenantQuotaUpdateStatus
{
    Updated = 0,
    NoChange = 1,
    ValidationFailed = 2,
    ReductionNotSupported = 3,
    ExceedsPlanLimit = 4
}

public enum TenantSubscriptionUpdateStatus
{
    Updated = 0,
    NoChange = 1,
    ValidationFailed = 2,
    QuotaExceedsPlanLimit = 3,
    InvalidTenantQuota = 4
}

public enum TenantStateTransitionStatus
{
    Transitioned = 0,
    AlreadyInTargetState = 1,
    InvalidStateTransition = 2
}

public enum TenantReactivationStatus
{
    Reactivated = 0,
    AlreadyActive = 1,
    InvalidState = 2,
    InvalidQuota = 3,
    ProvisioningNotCompleted = 4,
    CommercialValidityUnmet = 5
}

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
        UsesBilling = false;
    }

    public Guid Id { get; private set; }

    public string PublicId { get; private set; } = string.Empty;

    public string Name { get; private set; } = string.Empty;

    public string ContactEmail { get; private set; } = string.Empty;

    public int? MaxActiveAccounts { get; private set; }

    public Guid? PlanId { get; private set; }

    public DateOnly? ValidFrom { get; private set; }

    public DateOnly? ValidUntil { get; private set; }

    public TenantOperationalState OperationalState { get; private set; } = TenantOperationalState.PendienteAdmin;

    public bool? UsesBilling { get; private set; }

    public CommercialValidityStatus EvaluateCommercialValidity(DateTimeOffset utcNow) =>
        TenantCommercialValidityEvaluator.EvaluateStatus(PlanId, ValidFrom, ValidUntil, utcNow);

    public bool CanAuthenticateAt(DateTimeOffset utcNow) =>
        TenantCommercialValidityEvaluator.CanAuthenticate(OperationalState, PlanId, ValidFrom, ValidUntil, utcNow);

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

        if (!prerequisites.IdentityInitialAdminReady)
        {
            failures.Add(new TenantValidationError(
                nameof(TenantActivationPrerequisites.IdentityInitialAdminReady),
                "IDENTITY_STAGE_NOT_CONFIRMED",
                "Identity initial clinic administrator provisioning must be confirmed before activation."));
        }

        ValidateDurableProvisioningEvidence(
            prerequisites.InfrastructureResourceRef,
            prerequisites.ClinicalMigrationVersion,
            prerequisites.ClinicalEncryptionKeyVersion,
            prerequisites.ClinicalEncryptionKeyFingerprint,
            prerequisites.InitialAdminAccountId,
            failures);
    }

    private static void ValidateDurableProvisioningEvidence(
        string? infrastructureResourceRef,
        string? clinicalMigrationVersion,
        uint? clinicalEncryptionKeyVersion,
        byte[]? clinicalEncryptionKeyFingerprint,
        string? initialAdminAccountId,
        List<TenantValidationError> failures)
    {
        if (!IsValidInfrastructureReference(infrastructureResourceRef))
        {
            failures.Add(new TenantValidationError(
                nameof(TenantActivationPrerequisites.InfrastructureResourceRef),
                "INVALID_INFRASTRUCTURE_REF",
                "Valid confirmed InfrastructureResourceRef (namespace/cluster@uid) is required."));
        }

        if (!IsValidTechnicalReference(clinicalMigrationVersion))
        {
            failures.Add(new TenantValidationError(
                nameof(TenantActivationPrerequisites.ClinicalMigrationVersion),
                "INVALID_CLINICAL_MIGRATION_VERSION",
                "Confirmed ClinicalMigrationVersion is required."));
        }

        if (!HasValidClinicalEncryptionKeyEvidence(clinicalEncryptionKeyVersion, clinicalEncryptionKeyFingerprint))
        {
            failures.Add(new TenantValidationError(
                nameof(TenantActivationPrerequisites.ClinicalEncryptionKeyFingerprint),
                "MISSING_CLINICAL_KEY_EVIDENCE",
                "Confirmed ClinicalEncryptionKeyVersion (>= 1) and 32-byte ClinicalEncryptionKeyFingerprint are required."));
        }

        if (!IsValidNonEmptyUuid(initialAdminAccountId))
        {
            failures.Add(new TenantValidationError(
                nameof(TenantActivationPrerequisites.InitialAdminAccountId),
                "INVALID_INITIAL_ADMIN_ACCOUNT_ID",
                "Confirmed non-empty UUID InitialAdminAccountId from Identity is required."));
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

    private static bool IsValidInfrastructureReference(string? value) =>
        InfrastructureResourceReference.IsValid(value);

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

    public bool TryUpdateAdministrativeData(
        bool hasName,
        string? name,
        bool hasContactEmail,
        string? contactEmail,
        DateTimeOffset updatedAtUtc,
        out bool changed,
        out IReadOnlyList<TenantValidationError> errors)
    {
        changed = false;
        var validationErrors = new List<TenantValidationError>();

        if (!hasName && !hasContactEmail)
        {
            validationErrors.Add(new TenantValidationError(
                "body",
                "required",
                "At least one administrative field (name or contactEmail) must be provided."));
            errors = validationErrors;
            return false;
        }

        var effectiveName = Name;
        if (hasName)
        {
            effectiveName = AdministrativeValidation.ValidatePersonOrEntityName(
                name,
                nameof(Name),
                "Name",
                NameMinLength,
                NameMaxLength,
                validationErrors);
        }

        var effectiveEmail = ContactEmail;
        if (hasContactEmail)
        {
            effectiveEmail = AdministrativeValidation.ValidateEmail(
                contactEmail,
                nameof(ContactEmail),
                "ContactEmail",
                ContactEmailMaxLength,
                validationErrors);
        }

        if (validationErrors.Count > 0)
        {
            errors = validationErrors;
            return false;
        }

        if (string.Equals(effectiveName, Name, StringComparison.Ordinal)
            && string.Equals(effectiveEmail, ContactEmail, StringComparison.Ordinal))
        {
            errors = [];
            return true;
        }

        Name = effectiveName;
        ContactEmail = effectiveEmail;
        UpdatedAtUtc = updatedAtUtc.ToUniversalTime();
        ConcurrencyStamp = Guid.NewGuid();
        changed = true;
        errors = [];
        return true;
    }

    public bool TryUpdateQuota(
        int? maxActiveAccounts,
        DateTimeOffset updatedAtUtc,
        out TenantQuotaUpdateStatus status,
        out IReadOnlyList<TenantValidationError> errors,
        int? planMaxActiveAccounts = null)
    {
        var validationErrors = new List<TenantValidationError>();

        if (maxActiveAccounts is null)
        {
            validationErrors.Add(new TenantValidationError(
                nameof(MaxActiveAccounts),
                "required",
                "MaxActiveAccounts is required."));
            status = TenantQuotaUpdateStatus.ValidationFailed;
            errors = validationErrors;
            return false;
        }

        if (maxActiveAccounts.Value < MinMaxActiveAccounts)
        {
            validationErrors.Add(new TenantValidationError(
                nameof(MaxActiveAccounts),
                "range",
                $"MaxActiveAccounts must be at least {MinMaxActiveAccounts}."));
            status = TenantQuotaUpdateStatus.ValidationFailed;
            errors = validationErrors;
            return false;
        }

        if (MaxActiveAccounts.HasValue && maxActiveAccounts.Value < MaxActiveAccounts.Value)
        {
            validationErrors.Add(new TenantValidationError(
                nameof(MaxActiveAccounts),
                "quota_reduction_not_supported",
                "Reducing MaxActiveAccounts is not enabled until active account capacity coordination with Identity is ratified."));
            status = TenantQuotaUpdateStatus.ReductionNotSupported;
            errors = validationErrors;
            return false;
        }

        if (MaxActiveAccounts == maxActiveAccounts.Value)
        {
            status = TenantQuotaUpdateStatus.NoChange;
            errors = [];
            return true;
        }

        if (planMaxActiveAccounts.HasValue && maxActiveAccounts.Value > planMaxActiveAccounts.Value)
        {
            validationErrors.Add(new TenantValidationError(
                nameof(MaxActiveAccounts),
                "quota_exceeds_plan_limit",
                $"MaxActiveAccounts ({maxActiveAccounts.Value}) cannot exceed the assigned plan capacity ({planMaxActiveAccounts.Value})."));
            status = TenantQuotaUpdateStatus.ExceedsPlanLimit;
            errors = validationErrors;
            return false;
        }

        MaxActiveAccounts = maxActiveAccounts.Value;
        UpdatedAtUtc = updatedAtUtc.ToUniversalTime();
        ConcurrencyStamp = Guid.NewGuid();
        status = TenantQuotaUpdateStatus.Updated;
        errors = [];
        return true;
    }

    public bool TryAssignCommercialConditions(
        Plan plan,
        DateOnly? validFrom,
        DateOnly? validUntil,
        DateTimeOffset updatedAtUtc,
        out TenantSubscriptionUpdateStatus status,
        out IReadOnlyList<TenantValidationError> errors)
    {
        ArgumentNullException.ThrowIfNull(plan);

        var validationErrors = new List<TenantValidationError>();
        if (validFrom is null)
        {
            validationErrors.Add(new TenantValidationError(
                nameof(ValidFrom),
                "required",
                "ValidFrom is required."));
        }

        if (validUntil is null)
        {
            validationErrors.Add(new TenantValidationError(
                nameof(ValidUntil),
                "required",
                "ValidUntil is required."));
        }

        if (validFrom.HasValue && validUntil.HasValue && validUntil.Value <= validFrom.Value)
        {
            validationErrors.Add(new TenantValidationError(
                nameof(ValidUntil),
                "range",
                "ValidUntil must be strictly greater than ValidFrom."));
        }

        if (validationErrors.Count > 0)
        {
            status = TenantSubscriptionUpdateStatus.ValidationFailed;
            errors = validationErrors;
            return false;
        }

        if (MaxActiveAccounts is null or < MinMaxActiveAccounts)
        {
            status = TenantSubscriptionUpdateStatus.InvalidTenantQuota;
            errors =
            [
                new TenantValidationError(
                    nameof(MaxActiveAccounts),
                    "invalid_tenant_quota",
                    $"A positive {nameof(MaxActiveAccounts)} quota (>= {MinMaxActiveAccounts}) must be configured before assigning a plan.")
            ];
            return false;
        }

        if (MaxActiveAccounts.Value > plan.MaxActiveAccounts)
        {
            status = TenantSubscriptionUpdateStatus.QuotaExceedsPlanLimit;
            errors =
            [
                new TenantValidationError(
                    nameof(PlanId),
                    "quota_exceeds_plan_limit",
                    $"Current tenant quota ({MaxActiveAccounts.Value}) exceeds the selected plan capacity ({plan.MaxActiveAccounts}); automatic quota reduction is not permitted.")
            ];
            return false;
        }

        if (PlanId == plan.Id && ValidFrom == validFrom!.Value && ValidUntil == validUntil!.Value)
        {
            status = TenantSubscriptionUpdateStatus.NoChange;
            errors = [];
            return true;
        }

        PlanId = plan.Id;
        ValidFrom = validFrom!.Value;
        ValidUntil = validUntil!.Value;
        UpdatedAtUtc = updatedAtUtc.ToUniversalTime();
        ConcurrencyStamp = Guid.NewGuid();
        status = TenantSubscriptionUpdateStatus.Updated;
        errors = [];
        return true;
    }

    public bool TrySuspend(
        DateTimeOffset updatedAtUtc,
        out TenantStateTransitionStatus status)
    {
        if (OperationalState == TenantOperationalState.Suspendida)
        {
            status = TenantStateTransitionStatus.AlreadyInTargetState;
            return true;
        }

        if (OperationalState != TenantOperationalState.Activa)
        {
            status = TenantStateTransitionStatus.InvalidStateTransition;
            return false;
        }

        OperationalState = TenantOperationalState.Suspendida;
        UpdatedAtUtc = updatedAtUtc.ToUniversalTime();
        ConcurrencyStamp = Guid.NewGuid();
        status = TenantStateTransitionStatus.Transitioned;
        return true;
    }

    public bool TryReactivate(
        TenantProvisioningOperation? initialProvisioningOperation,
        DateTimeOffset updatedAtUtc,
        out TenantReactivationStatus status,
        out string? failureReason)
    {
        if (OperationalState == TenantOperationalState.Activa)
        {
            status = TenantReactivationStatus.AlreadyActive;
            failureReason = null;
            return true;
        }

        if (OperationalState != TenantOperationalState.Suspendida)
        {
            status = TenantReactivationStatus.InvalidState;
            failureReason = $"Tenant in '{OperationalState.ToCode()}' state cannot be administratively reactivated; only suspended clinics can be reactivated.";
            return false;
        }

        if (MaxActiveAccounts is null or < MinMaxActiveAccounts)
        {
            status = TenantReactivationStatus.InvalidQuota;
            failureReason = $"A positive {nameof(MaxActiveAccounts)} quota (>= {MinMaxActiveAccounts}) is required before administrative reactivation.";
            return false;
        }

        if (!HasCoherentCompletedInitialProvisioning(initialProvisioningOperation, out failureReason))
        {
            status = TenantReactivationStatus.ProvisioningNotCompleted;
            return false;
        }

        var commercialValidity = EvaluateCommercialValidity(updatedAtUtc);
        if (commercialValidity != CommercialValidityStatus.Valid)
        {
            status = TenantReactivationStatus.CommercialValidityUnmet;
            failureReason = $"Tenant commercial validity is '{commercialValidity.ToCode()}'; a valid active plan and commercial validity window are required before administrative reactivation.";
            return false;
        }

        OperationalState = TenantOperationalState.Activa;
        UpdatedAtUtc = updatedAtUtc.ToUniversalTime();
        ConcurrencyStamp = Guid.NewGuid();
        status = TenantReactivationStatus.Reactivated;
        failureReason = null;
        return true;
    }

    public void UpdateBillingApplicability(
        bool usesBilling,
        DateTimeOffset updatedAtUtc,
        out bool changed)
    {
        if (UsesBilling == usesBilling)
        {
            changed = false;
            return;
        }

        UsesBilling = usesBilling;
        UpdatedAtUtc = updatedAtUtc.ToUniversalTime();
        ConcurrencyStamp = Guid.NewGuid();
        changed = true;
    }

    private bool HasCoherentCompletedInitialProvisioning(
        TenantProvisioningOperation? operation,
        out string? failureReason)
    {
        if (operation is null)
        {
            failureReason = "A completed initial provisioning operation is required before administrative reactivation.";
            return false;
        }

        if (operation.TenantId != Id
            || operation.Status != ProvisioningOperationStatus.Completed
            || !operation.CompletedAtUtc.HasValue)
        {
            failureReason = "Initial provisioning operation must belong to the tenant and be coherently COMPLETED.";
            return false;
        }

        var failures = new List<TenantValidationError>();
        if (operation.InfrastructureStageState != ProvisioningStageState.Confirmed
            || operation.ServiceDatabasesStageState != ProvisioningStageState.Confirmed
            || operation.ClinicalStageState != ProvisioningStageState.Confirmed
            || operation.IdentityStageState != ProvisioningStageState.Confirmed)
        {
            failureReason = "All four initial provisioning stages must remain CONFIRMED before administrative reactivation.";
            return false;
        }

        ValidateDurableProvisioningEvidence(
            operation.InfrastructureResourceRef,
            operation.ClinicalMigrationVersion,
            operation.ClinicalEncryptionKeyVersion,
            operation.ClinicalEncryptionKeyFingerprint,
            operation.InitialAdminAccountId,
            failures);

        if (failures.Count > 0)
        {
            failureReason = failures[0].Message;
            return false;
        }

        failureReason = null;
        return true;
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
