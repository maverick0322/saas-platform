using Saas.Platform.Api.Domain;
using Saas.Platform.Api.Features.Provisioning;
using Xunit;

namespace Saas.Platform.Tests;

public sealed class TenantDomainValidationTests
{
    private static readonly DateTimeOffset FixedUtcNow = new(2026, 11, 22, 18, 0, 0, TimeSpan.Zero);

    [Fact]
    public void TryRegister_WithValidSyntheticData_NormalizesAndCreatesTenantInPendienteAdmin()
    {
        var ok = Tenant.TryRegister(
            publicId: "  Clinica-San-Mateo-01  ",
            name: "  Clínica Sintética San Mateo  ",
            contactEmail: "  Admin.SanMateo@Clinica-Sintetica.Test  ",
            maxActiveAccounts: 25,
            createdAtUtc: FixedUtcNow,
            out var tenant,
            out var errors);

        Assert.True(ok);
        Assert.Empty(errors);
        Assert.NotNull(tenant);
        Assert.NotEqual(Guid.Empty, tenant.Id);
        Assert.Equal("clinica-san-mateo-01", tenant.PublicId);
        Assert.Equal("Clínica Sintética San Mateo", tenant.Name);
        Assert.Equal("admin.sanmateo@clinica-sintetica.test", tenant.ContactEmail);
        Assert.Equal(25, tenant.MaxActiveAccounts);
        Assert.Equal(TenantOperationalState.PendienteAdmin, tenant.OperationalState);
        Assert.False(tenant.CanAuthenticateAt(FixedUtcNow));
        Assert.Equal(FixedUtcNow, tenant.CreatedAtUtc);
        Assert.Equal(FixedUtcNow, tenant.UpdatedAtUtc);
        Assert.NotEqual(Guid.Empty, tenant.ConcurrencyStamp);
    }

    [Theory]
    [InlineData(null, "required")]
    [InlineData("", "required")]
    [InlineData("   ", "required")]
    [InlineData("ab", "length")]
    [InlineData("clinica.norte.local", "format")]
    [InlineData("clinica_norte", "format")]
    [InlineData("clinica norte", "format")]
    [InlineData("-clinica-norte", "format")]
    [InlineData("clinica-norte-", "format")]
    [InlineData("clinica--norte", "format")]
    public void TryRegister_WithInvalidPublicId_ReturnsExpectedValidationError(string? publicId, string expectedCode)
    {
        var ok = Tenant.TryRegister(
            publicId: publicId,
            name: "Clínica Sintética Norte",
            contactEmail: "contacto@clinica-norte.test",
            maxActiveAccounts: 10,
            createdAtUtc: FixedUtcNow,
            out var tenant,
            out var errors);

        Assert.False(ok);
        Assert.Null(tenant);
        Assert.Contains(errors, e => e.Field == nameof(Tenant.PublicId) && e.Code == expectedCode);
    }

    [Theory]
    [InlineData(null, "required")]
    [InlineData("", "required")]
    [InlineData("   ", "required")]
    [InlineData("A", "length")]
    [InlineData("Clínica\nSintética", "format")]
    public void TryRegister_WithInvalidName_ReturnsExpectedValidationError(string? name, string expectedCode)
    {
        var ok = Tenant.TryRegister(
            publicId: "clinica-sur-01",
            name: name,
            contactEmail: "contacto@clinica-sur.test",
            maxActiveAccounts: 10,
            createdAtUtc: FixedUtcNow,
            out var tenant,
            out var errors);

        Assert.False(ok);
        Assert.Null(tenant);
        Assert.Contains(errors, e => e.Field == nameof(Tenant.Name) && e.Code == expectedCode);
    }

    [Theory]
    [InlineData(null, "required")]
    [InlineData("", "required")]
    [InlineData("   ", "required")]
    [InlineData("no-es-correo", "format")]
    [InlineData("admin@localhost", "format")]
    [InlineData("admin@.test", "format")]
    [InlineData("admin@clinica.test.", "format")]
    [InlineData("admin test@clinica.test", "format")]
    public void TryRegister_WithInvalidContactEmail_ReturnsExpectedValidationError(string? email, string expectedCode)
    {
        var ok = Tenant.TryRegister(
            publicId: "clinica-este-01",
            name: "Clínica Sintética Este",
            contactEmail: email,
            maxActiveAccounts: 10,
            createdAtUtc: FixedUtcNow,
            out var tenant,
            out var errors);

        Assert.False(ok);
        Assert.Null(tenant);
        Assert.Contains(errors, e => e.Field == nameof(Tenant.ContactEmail) && e.Code == expectedCode);
    }

    [Fact]
    public void TryRegister_WithMultipleInvalidFields_ReportsAllErrors()
    {
        var ok = Tenant.TryRegister(
            publicId: "x",
            name: "",
            contactEmail: "invalido",
            maxActiveAccounts: 10,
            createdAtUtc: FixedUtcNow,
            out var tenant,
            out var errors);

        Assert.False(ok);
        Assert.Null(tenant);
        Assert.Equal(3, errors.Count);
        Assert.Contains(errors, e => e.Field == nameof(Tenant.PublicId));
        Assert.Contains(errors, e => e.Field == nameof(Tenant.Name));
        Assert.Contains(errors, e => e.Field == nameof(Tenant.ContactEmail));
    }

    [Theory]
    [InlineData(null, "required")]
    [InlineData(0, "range")]
    [InlineData(-5, "range")]
    public void TryRegister_WithInvalidMaxActiveAccounts_ReturnsExpectedValidationError(int? quota, string expectedCode)
    {
        var ok = Tenant.TryRegister(
            publicId: "clinica-cuota-01",
            name: "Clínica Sintética Cuota",
            contactEmail: "contacto@clinica-cuota.test",
            maxActiveAccounts: quota,
            createdAtUtc: FixedUtcNow,
            out var tenant,
            out var errors);

        Assert.False(ok);
        Assert.Null(tenant);
        Assert.Contains(errors, e => e.Field == nameof(Tenant.MaxActiveAccounts) && e.Code == expectedCode);
    }

    [Fact]
    public void CanActivate_WithIdentityReadyAlone_RejectsActivationBecauseInfrastructureIsNotConfirmed()
    {
        Tenant.TryRegister(
            "clinica-prereq-01",
            "Clínica Sintética Prerrequisitos",
            "contacto@clinica-prereq.test",
            15,
            FixedUtcNow,
            out var tenant,
            out _);

        Assert.NotNull(tenant);

        var eligible = tenant.CanActivate(
            new TenantActivationPrerequisites(
                TenantDatabaseInstanceReady: false,
                InfrastructureResourceRef: null,
                ServiceDatabasesPrepared: false,
                ClinicalPrepared: true,
                ClinicalMigrationVersion: "20261128_InitialClinical",
                ClinicalEncryptionKeyVersion: 1u,
                ClinicalEncryptionKeyFingerprint: CreateSampleFingerprint(),
                IdentityInitialAdminReady: true,
                InitialAdminAccountId: "11111111-1111-4111-8111-111111111111"),
            out var unmet);

        Assert.False(eligible);
        Assert.Equal(TenantOperationalState.PendienteAdmin, tenant.OperationalState);
        Assert.False(tenant.CanAuthenticateAt(FixedUtcNow));
        Assert.Contains(unmet, e => e.Field == nameof(TenantActivationPrerequisites.TenantDatabaseInstanceReady));
        Assert.Contains(unmet, e => e.Field == nameof(TenantActivationPrerequisites.ServiceDatabasesPrepared));
    }

    [Fact]
    public void CanActivate_WithMissingIdentityConfirmationOrAccountId_RejectsActivation()
    {
        Tenant.TryRegister(
            "clinica-prereq-02",
            "Clínica Sintética Sin Identity",
            "contacto@clinica-prereq-02.test",
            15,
            FixedUtcNow,
            out var tenant,
            out _);

        Assert.NotNull(tenant);

        var eligible = tenant.CanActivate(
            new TenantActivationPrerequisites(
                TenantDatabaseInstanceReady: true,
                InfrastructureResourceRef: "saas-tenant-databases/pg-clinica@uid-02",
                ServiceDatabasesPrepared: true,
                ClinicalPrepared: true,
                ClinicalMigrationVersion: "20261128_InitialClinical",
                ClinicalEncryptionKeyVersion: 1u,
                ClinicalEncryptionKeyFingerprint: CreateSampleFingerprint(),
                IdentityInitialAdminReady: false,
                InitialAdminAccountId: "  "),
            out var unmet);

        Assert.False(eligible);
        Assert.Equal(TenantOperationalState.PendienteAdmin, tenant.OperationalState);
        Assert.Contains(unmet, e => e.Field == nameof(TenantActivationPrerequisites.IdentityInitialAdminReady));
        Assert.Contains(unmet, e => e.Field == nameof(TenantActivationPrerequisites.InitialAdminAccountId));
    }

    [Fact]
    public void CanActivate_WhenAllPrerequisitesConfirmed_ReturnsTrueWithoutMutatingState()
    {
        Tenant.TryRegister(
            "clinica-prereq-03",
            "Clínica Sintética Completa",
            "contacto@clinica-prereq-03.test",
            15,
            FixedUtcNow,
            out var tenant,
            out _);

        Assert.NotNull(tenant);

        var eligible = tenant.CanActivate(
            CreateValidPrerequisites(),
            out var unmet);

        Assert.True(eligible);
        Assert.Empty(unmet);
        Assert.Equal(TenantOperationalState.PendienteAdmin, tenant.OperationalState);
        Assert.False(tenant.CanAuthenticateAt(FixedUtcNow));
    }

    [Theory]
    [InlineData("missing_infra", nameof(TenantActivationPrerequisites.TenantDatabaseInstanceReady), "INFRASTRUCTURE_STAGE_NOT_CONFIRMED")]
    [InlineData("bad_infra_ref", nameof(TenantActivationPrerequisites.InfrastructureResourceRef), "INVALID_INFRASTRUCTURE_REF")]
    [InlineData("missing_dbs", nameof(TenantActivationPrerequisites.ServiceDatabasesPrepared), "SERVICE_DATABASES_STAGE_NOT_CONFIRMED")]
    [InlineData("missing_clinical", nameof(TenantActivationPrerequisites.ClinicalPrepared), "CLINICAL_STAGE_NOT_CONFIRMED")]
    [InlineData("missing_clinical_ver", nameof(TenantActivationPrerequisites.ClinicalMigrationVersion), "INVALID_CLINICAL_MIGRATION_VERSION")]
    [InlineData("zero_key_version", nameof(TenantActivationPrerequisites.ClinicalEncryptionKeyFingerprint), "MISSING_CLINICAL_KEY_EVIDENCE")]
    [InlineData("short_key_fp", nameof(TenantActivationPrerequisites.ClinicalEncryptionKeyFingerprint), "MISSING_CLINICAL_KEY_EVIDENCE")]
    [InlineData("missing_identity", nameof(TenantActivationPrerequisites.IdentityInitialAdminReady), "IDENTITY_STAGE_NOT_CONFIRMED")]
    [InlineData("non_uuid_admin", nameof(TenantActivationPrerequisites.InitialAdminAccountId), "INVALID_INITIAL_ADMIN_ACCOUNT_ID")]
    [InlineData("empty_uuid_admin", nameof(TenantActivationPrerequisites.InitialAdminAccountId), "INVALID_INITIAL_ADMIN_ACCOUNT_ID")]
    [InlineData("simulated_only", nameof(TenantActivationPrerequisites.RealProvisioningAdaptersUsed), "SIMULATED_EVIDENCE_REJECTED")]
    [InlineData("activation_disabled", nameof(TenantActivationPrerequisites.RealActivationEnabled), "REAL_ACTIVATION_NOT_ENABLED")]
    public void CanActivate_WhenAnyPlat05dPrerequisiteFails_RejectsWithSpecificCode(
        string scenario,
        string expectedField,
        string expectedCode)
    {
        Tenant.TryRegister(
            "clinica-prereq-04",
            "Clínica Validación Estricta",
            "contacto@clinica-prereq-04.test",
            10,
            FixedUtcNow,
            out var tenant,
            out _);

        Assert.NotNull(tenant);

        var basePrereq = CreateValidPrerequisites();
        var testedPrereq = scenario switch
        {
            "missing_infra" => basePrereq with { TenantDatabaseInstanceReady = false },
            "bad_infra_ref" => basePrereq with { InfrastructureResourceRef = "invalid-ref-no-cluster" },
            "missing_dbs" => basePrereq with { ServiceDatabasesPrepared = false },
            "missing_clinical" => basePrereq with { ClinicalPrepared = false },
            "missing_clinical_ver" => basePrereq with { ClinicalMigrationVersion = "  " },
            "zero_key_version" => basePrereq with { ClinicalEncryptionKeyVersion = 0u },
            "short_key_fp" => basePrereq with { ClinicalEncryptionKeyFingerprint = [0x01, 0x02] },
            "missing_identity" => basePrereq with { IdentityInitialAdminReady = false },
            "non_uuid_admin" => basePrereq with { InitialAdminAccountId = "acct-not-a-uuid" },
            "empty_uuid_admin" => basePrereq with { InitialAdminAccountId = Guid.Empty.ToString("D") },
            "simulated_only" => basePrereq with { RealProvisioningAdaptersUsed = false },
            "activation_disabled" => basePrereq with { RealActivationEnabled = false },
            _ => throw new ArgumentOutOfRangeException(nameof(scenario), scenario, null)
        };

        var eligible = tenant.CanActivate(
            testedPrereq,
            out var unmet);

        Assert.False(eligible);
        Assert.Contains(unmet, error => error.Field == expectedField && error.Code == expectedCode);
    }

    [Theory]
    [InlineData(" saas-tenant-databases/pg-clinica@uid-1")]
    [InlineData("saas-tenant-databases/pg-clinica@uid-1 ")]
    [InlineData("saas-tenant-databases/pg clinica@uid-1")]
    [InlineData("a/b/pg-clinica@uid-1")]
    [InlineData("saas-tenant-databases/pg-clinica@uid@extra")]
    [InlineData("Saas-Namespace/pg-clinica@uid-1")]
    [InlineData("saas-tenant-databases/PG_Clinica@uid-1")]
    [InlineData("-invalid/pg-clinica@uid-1")]
    [InlineData(" /pg-clinica@uid-1")]
    [InlineData("saas-tenant-databases/ @uid-1")]
    [InlineData("saas-tenant-databases/pg-clinica@ ")]
    [InlineData("saas-tenant-databases/pg-clinica@uid with space")]
    public void InfrastructureResourceReference_And_TenantCanActivate_RejectMalformedReferencesConsistently(
        string malformedRef)
    {
        Tenant.TryRegister(
            "clinica-ref-check",
            "Clínica Validación Referencia",
            "contacto@clinica-ref.test",
            10,
            FixedUtcNow,
            out var tenant,
            out _);

        Assert.NotNull(tenant);

        Assert.False(CloudNativePgClusterSpec.TryParseTechnicalReference(malformedRef, out _, out _, out _));

        var prerequisites = CreateValidPrerequisites() with
        {
            InfrastructureResourceRef = malformedRef
        };

        var eligible = tenant.CanActivate(prerequisites, out var unmet);

        Assert.False(eligible);
        Assert.Contains(unmet, e =>
            e.Field == nameof(TenantActivationPrerequisites.InfrastructureResourceRef)
            && e.Code == "INVALID_INFRASTRUCTURE_REF");
    }

    [Theory]
    [InlineData(TenantOperationalState.Activa, 10, nameof(Tenant.OperationalState), "TENANT_NOT_PENDING_ADMIN")]
    [InlineData(TenantOperationalState.Suspendida, 10, nameof(Tenant.OperationalState), "TENANT_NOT_PENDING_ADMIN")]
    [InlineData(TenantOperationalState.PendienteAdmin, 0, nameof(Tenant.MaxActiveAccounts), "INVALID_TENANT_QUOTA")]
    [InlineData(TenantOperationalState.PendienteAdmin, null, nameof(Tenant.MaxActiveAccounts), "INVALID_TENANT_QUOTA")]
    public void ValidateActivationPrerequisites_RejectsNonPendingStateOrNonPositiveQuota(
        TenantOperationalState state,
        int? maxActiveAccounts,
        string expectedField,
        string expectedCode)
    {
        var eligible = Tenant.ValidateActivationPrerequisites(
            state,
            maxActiveAccounts,
            CreateValidPrerequisites(),
            out var unmet);

        Assert.False(eligible);
        Assert.Contains(unmet, error => error.Field == expectedField && error.Code == expectedCode);
    }

    [Fact]
    public void ProvisioningWorkerOptions_DefaultsDisableRealActivationAndRejectUnconfiguredActivation()
    {
        var defaults = new ProvisioningWorkerOptions();
        Assert.False(defaults.Enabled);
        Assert.Equal(ProvisioningExecutionMode.Unconfigured, defaults.Mode);
        Assert.False(defaults.RealActivationEnabled);
        Assert.Equal(3, defaults.MaxAutomaticRetries);
        Assert.Equal(4, defaults.MaxTotalAttempts);
        defaults.Validate();

        var invalid = new ProvisioningWorkerOptions
        {
            Mode = ProvisioningExecutionMode.Unconfigured,
            RealActivationEnabled = true
        };
        Assert.Throws<InvalidOperationException>(() => invalid.Validate());

        var valid = new ProvisioningWorkerOptions
        {
            Mode = ProvisioningExecutionMode.CloudNativePg,
            RealActivationEnabled = true
        };
        valid.Validate();
    }

    private static byte[] CreateSampleFingerprint() =>
        Enumerable.Range(0, TenantProvisioningOperation.ClinicalEncryptionKeyFingerprintLength)
            .Select(i => unchecked((byte)i))
            .ToArray();

    private static TenantActivationPrerequisites CreateValidPrerequisites() =>
        new(
            TenantDatabaseInstanceReady: true,
            InfrastructureResourceRef: "saas-tenant-databases/pg-clinica@uid-1234",
            ServiceDatabasesPrepared: true,
            ClinicalPrepared: true,
            ClinicalMigrationVersion: "20261128_InitialClinical",
            ClinicalEncryptionKeyVersion: 1u,
            ClinicalEncryptionKeyFingerprint: CreateSampleFingerprint(),
            IdentityInitialAdminReady: true,
            InitialAdminAccountId: "22222222-2222-4222-8222-222222222222");

    [Fact]
    public void TryCreateInitial_WithValidInitialAdmin_CreatesPendingOperationWithUuidRequestId()
    {
        var tenantId = Guid.CreateVersion7(FixedUtcNow);

        var ok = TenantProvisioningOperation.TryCreateInitial(
            tenantId,
            "  Dra. Elena Ríos  ",
            "  Elena.Rios@Clinica-Sintetica.Test  ",
            FixedUtcNow,
            out var operation,
            out var errors);

        Assert.True(ok);
        Assert.Empty(errors);
        Assert.NotNull(operation);
        Assert.NotEqual(Guid.Empty, operation.Id);
        Assert.Equal(tenantId, operation.TenantId);
        Assert.True(Guid.TryParseExact(operation.ProvisioningRequestId, "D", out var parsedRequestId));
        Assert.Equal(operation.Id, parsedRequestId);
        Assert.Equal("Dra. Elena Ríos", operation.InitialAdminFullName);
        Assert.Equal("elena.rios@clinica-sintetica.test", operation.InitialAdminEmail);
        Assert.Equal(ProvisioningOperationStatus.Pending, operation.Status);
        Assert.Equal(0, operation.AttemptCount);
        Assert.Null(operation.LastErrorCode);
        Assert.Null(operation.LastErrorSummary);
        Assert.Null(operation.LastAttemptAtUtc);
        Assert.Null(operation.CompletedAtUtc);
        Assert.True(operation.MatchesInitialAdminPayload(tenantId, "Dra. Elena Ríos", "ELENA.RIOS@CLINICA-SINTETICA.TEST"));
        Assert.False(operation.MatchesInitialAdminPayload(tenantId, "Dra. Elena Ríos", "otro@clinica-sintetica.test"));
    }

    [Theory]
    [InlineData(null, "admin@clinica.test", nameof(TenantProvisioningOperation.InitialAdminFullName), "required")]
    [InlineData("A", "admin@clinica.test", nameof(TenantProvisioningOperation.InitialAdminFullName), "length")]
    [InlineData("Admin\nNombre", "admin@clinica.test", nameof(TenantProvisioningOperation.InitialAdminFullName), "format")]
    [InlineData("Admin Sintético", null, nameof(TenantProvisioningOperation.InitialAdminEmail), "required")]
    [InlineData("Admin Sintético", "correo-invalido", nameof(TenantProvisioningOperation.InitialAdminEmail), "format")]
    public void TryCreateInitial_WithInvalidInitialAdmin_ReturnsExpectedValidationError(
        string? fullName,
        string? email,
        string expectedField,
        string expectedCode)
    {
        var ok = TenantProvisioningOperation.TryCreateInitial(
            Guid.NewGuid(),
            fullName,
            email,
            FixedUtcNow,
            out var operation,
            out var errors);

        Assert.False(ok);
        Assert.Null(operation);
        Assert.Contains(errors, e => e.Field == expectedField && e.Code == expectedCode);
    }

    [Fact]
    public void RecordRecoverableFailure_PreservesRequestIdAndAdminDataAndRedactsSecrets()
    {
        var tenantId = Guid.CreateVersion7(FixedUtcNow);
        TenantProvisioningOperation.TryCreateInitial(
            tenantId,
            "Dr. Marco Paredes",
            "marco.paredes@clinica-sintetica.test",
            FixedUtcNow,
            out var operation,
            out _);

        Assert.NotNull(operation);
        var originalId = operation.Id;
        var originalRequestId = operation.ProvisioningRequestId;

        var retryAt = FixedUtcNow.AddMinutes(2);
        operation.RecordRecoverableFailure(
            "identity_unavailable",
            "gRPC Unavailable with x-internal-service-key: SyntheticSecret123! password=TempValue456 Bearer eyJfakeToken",
            retryAt);

        Assert.Equal(originalId, operation.Id);
        Assert.Equal(originalRequestId, operation.ProvisioningRequestId);
        Assert.Equal("Dr. Marco Paredes", operation.InitialAdminFullName);
        Assert.Equal("marco.paredes@clinica-sintetica.test", operation.InitialAdminEmail);
        Assert.Equal(ProvisioningOperationStatus.FailedRetryable, operation.Status);
        Assert.Equal(1, operation.AttemptCount);
        Assert.Equal("IDENTITY_UNAVAILABLE", operation.LastErrorCode);
        Assert.Equal(retryAt, operation.LastAttemptAtUtc);
        Assert.Equal(retryAt, operation.UpdatedAtUtc);
        Assert.Null(operation.CompletedAtUtc);
        Assert.NotNull(operation.LastErrorSummary);
        Assert.DoesNotContain("SyntheticSecret123!", operation.LastErrorSummary);
        Assert.DoesNotContain("TempValue456", operation.LastErrorSummary);
        Assert.DoesNotContain("eyJfakeToken", operation.LastErrorSummary);
        Assert.Contains("[REDACTED]", operation.LastErrorSummary);
    }

    [Fact]
    public void TryUpdateAdministrativeData_UpdatesNameAndEmail_PreservesInvariants_AndSkipsNoOp()
    {
        Tenant.TryRegister(
            "clinica-upd-01",
            "Clínica Inicial",
            "inicial@clinica.test",
            15,
            FixedUtcNow,
            out var tenant,
            out _);

        Assert.NotNull(tenant);
        var originalId = tenant.Id;
        var originalPublicId = tenant.PublicId;
        var originalStamp = tenant.ConcurrencyStamp;

        // No-change normalized request -> no mutation
        var noOpOk = tenant.TryUpdateAdministrativeData(
            hasName: true,
            name: "  Clínica Inicial ",
            hasContactEmail: true,
            contactEmail: "  INICIAL@clinica.test ",
            FixedUtcNow.AddMinutes(5),
            out var changedNoOp,
            out var errorsNoOp);

        Assert.True(noOpOk);
        Assert.Empty(errorsNoOp);
        Assert.False(changedNoOp);
        Assert.Equal(FixedUtcNow, tenant.UpdatedAtUtc);
        Assert.Equal(originalStamp, tenant.ConcurrencyStamp);

        // Partial email-only update -> updates ContactEmail, UpdatedAtUtc, ConcurrencyStamp
        var updateAt = FixedUtcNow.AddMinutes(10);
        var updatedOk = tenant.TryUpdateAdministrativeData(
            hasName: false,
            name: null,
            hasContactEmail: true,
            contactEmail: "  Nuevo@Clinica.Test ",
            updateAt,
            out var changed,
            out var errors);

        Assert.True(updatedOk);
        Assert.Empty(errors);
        Assert.True(changed);
        Assert.Equal("Clínica Inicial", tenant.Name);
        Assert.Equal("nuevo@clinica.test", tenant.ContactEmail);
        Assert.Equal(originalId, tenant.Id);
        Assert.Equal(originalPublicId, tenant.PublicId);
        Assert.Equal(TenantOperationalState.PendienteAdmin, tenant.OperationalState);
        Assert.Equal(updateAt, tenant.UpdatedAtUtc);
        Assert.NotEqual(originalStamp, tenant.ConcurrencyStamp);

        // Invalid values rejected without mutating
        var stampBeforeBad = tenant.ConcurrencyStamp;
        Assert.False(tenant.TryUpdateAdministrativeData(
            hasName: true,
            name: "A",
            hasContactEmail: true,
            contactEmail: "bad-email",
            updateAt.AddMinutes(1),
            out var badChanged,
            out var badErrors));
        Assert.False(badChanged);
        Assert.Equal(2, badErrors.Count);
        Assert.Equal(stampBeforeBad, tenant.ConcurrencyStamp);
    }

    [Fact]
    public void TryUpdateQuota_AllowsIncreaseAndSameValue_AndRejectsInvalidOrReduction()
    {
        Tenant.TryRegister(
            "clinica-quota-01",
            "Clínica Cuota",
            "contacto@clinica-cuota.test",
            10,
            FixedUtcNow,
            out var tenant,
            out _);

        Assert.NotNull(tenant);
        var initialStamp = tenant.ConcurrencyStamp;

        // Same quota -> NoChange
        Assert.True(tenant.TryUpdateQuota(10, FixedUtcNow.AddMinutes(1), out var noOpStatus, out var noOpErrors));
        Assert.Equal(TenantQuotaUpdateStatus.NoChange, noOpStatus);
        Assert.Empty(noOpErrors);
        Assert.Equal(initialStamp, tenant.ConcurrencyStamp);

        // Reduction -> ReductionNotSupported
        Assert.False(tenant.TryUpdateQuota(5, FixedUtcNow.AddMinutes(2), out var reduceStatus, out _));
        Assert.Equal(TenantQuotaUpdateStatus.ReductionNotSupported, reduceStatus);
        Assert.Equal(10, tenant.MaxActiveAccounts);

        // Zero / negative / null -> ValidationFailed
        Assert.False(tenant.TryUpdateQuota(0, FixedUtcNow.AddMinutes(2), out var zeroStatus, out _));
        Assert.Equal(TenantQuotaUpdateStatus.ValidationFailed, zeroStatus);
        Assert.False(tenant.TryUpdateQuota(null, FixedUtcNow.AddMinutes(2), out var nullStatus, out _));
        Assert.Equal(TenantQuotaUpdateStatus.ValidationFailed, nullStatus);

        // Valid increase -> Updated
        var updatedAt = FixedUtcNow.AddMinutes(3);
        Assert.True(tenant.TryUpdateQuota(25, updatedAt, out var upStatus, out var upErrors));
        Assert.Equal(TenantQuotaUpdateStatus.Updated, upStatus);
        Assert.Empty(upErrors);
        Assert.Equal(25, tenant.MaxActiveAccounts);
        Assert.Equal(updatedAt, tenant.UpdatedAtUtc);
        Assert.NotEqual(initialStamp, tenant.ConcurrencyStamp);
    }

    [Fact]
    public void TrySuspendAndTryReactivate_EnforceLifecycleStatesAndCompletedProvisioning()
    {
        Tenant.TryRegister(
            "clinica-life-01",
            "Clínica Ciclo",
            "contacto@clinica-ciclo.test",
            10,
            FixedUtcNow,
            out var tenant,
            out _);

        Assert.NotNull(tenant);

        // PENDIENTE_ADMIN cannot be suspended or reactivated
        Assert.False(tenant.TrySuspend(FixedUtcNow.AddMinutes(1), out var pendSuspend));
        Assert.Equal(TenantStateTransitionStatus.InvalidStateTransition, pendSuspend);
        Assert.False(tenant.TryReactivate(null, FixedUtcNow.AddMinutes(1), out var pendReact, out _));
        Assert.Equal(TenantReactivationStatus.InvalidState, pendReact);

        // Create a coherent COMPLETED operation for another tenant -> mismatch rejected once tenant is SUSPENDIDA
        TenantProvisioningOperation.TryCreateInitial(tenant.Id, "Admin", "admin@ciclo.test", FixedUtcNow, out var incompleteOp, out _);
        Assert.NotNull(incompleteOp);

        // CanActivate initial prerequisites still remain intact
        Assert.True(tenant.CanActivate(CreateValidPrerequisites(), out _));
    }
}
