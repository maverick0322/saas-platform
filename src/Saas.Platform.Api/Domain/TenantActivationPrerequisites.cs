namespace Saas.Platform.Api.Domain;

/// <summary>
/// Prerrequisitos obligatorios exigidos por ADR-0002, ADR-0003 y PLAT-05D antes de habilitar
/// operativamente una clínica en estado ACTIVA.
/// Ninguna etapa parcial (como Identity READY o Clinical READY) es suficiente por sí sola.
/// </summary>
public sealed record TenantActivationPrerequisites(
    bool TenantDatabaseInstanceReady,
    string? InfrastructureResourceRef,
    bool ServiceDatabasesPrepared,
    bool ClinicalPrepared,
    string? ClinicalMigrationVersion,
    uint? ClinicalEncryptionKeyVersion,
    byte[]? ClinicalEncryptionKeyFingerprint,
    bool IdentityInitialAdminReady,
    string? InitialAdminAccountId,
    bool RealProvisioningAdaptersUsed = true,
    bool RealActivationEnabled = true);
