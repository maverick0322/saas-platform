using Saas.Platform.Api.Domain;
using Xunit;

namespace Saas.Platform.Tests;

public sealed class Plat07CommercialDomainTests
{
    private static readonly DateTimeOffset BaseUtc = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void PlanTryCreate_ValidatesNormalizationFormatAndPositiveCapacity()
    {
        var ok = Plan.TryCreate(
            "  Plan-Clinica-01  ",
            "  Plan Clínica Básica  ",
            25,
            BaseUtc,
            out var plan,
            out var errors);

        Assert.True(ok);
        Assert.Empty(errors);
        Assert.NotNull(plan);
        Assert.Equal("plan-clinica-01", plan.Code);
        Assert.Equal("Plan Clínica Básica", plan.Name);
        Assert.Equal(25, plan.MaxActiveAccounts);

        Assert.False(Plan.TryCreate("bad.code", "Nombre", 10, BaseUtc, out _, out var badCodeErrors));
        Assert.Contains(badCodeErrors, e => e.Field == nameof(Plan.Code) && e.Code == "format");

        Assert.False(Plan.TryCreate("plan-zero", "Nombre", 0, BaseUtc, out _, out var badCapErrors));
        Assert.Contains(badCapErrors, e => e.Field == nameof(Plan.MaxActiveAccounts) && e.Code == "range");
    }

    [Fact]
    public void CommercialValidity_EvaluatesFixedGmtMinus6Boundaries_InclusiveStartExclusiveEnd()
    {
        var planId = Guid.NewGuid();
        var validFrom = new DateOnly(2026, 12, 1);
        var validUntil = new DateOnly(2027, 1, 1);

        // Sin plan -> NOT_ASSIGNED y no autentica aunque esté ACTIVA
        Assert.Equal(
            CommercialValidityStatus.NotAssigned,
            TenantCommercialValidityEvaluator.EvaluateStatus(null, null, null, BaseUtc));
        Assert.False(TenantCommercialValidityEvaluator.CanAuthenticate(
            TenantOperationalState.Activa, null, null, null, BaseUtc));

        // 2026-11-30 23:59:59.999 GMT-6 == 2026-12-01 05:59:59.999 UTC -> NOT_STARTED
        var justBeforeStartUtc = new DateTimeOffset(2026, 12, 1, 5, 59, 59, 999, TimeSpan.Zero);
        Assert.Equal(
            CommercialValidityStatus.NotStarted,
            TenantCommercialValidityEvaluator.EvaluateStatus(planId, validFrom, validUntil, justBeforeStartUtc));
        Assert.False(TenantCommercialValidityEvaluator.CanAuthenticate(
            TenantOperationalState.Activa, planId, validFrom, validUntil, justBeforeStartUtc));

        // 2026-12-01 00:00:00.000 GMT-6 == 2026-12-01 06:00:00.000 UTC -> VALID (inicio inclusivo)
        var exactStartUtc = new DateTimeOffset(2026, 12, 1, 6, 0, 0, 0, TimeSpan.Zero);
        Assert.Equal(
            CommercialValidityStatus.Valid,
            TenantCommercialValidityEvaluator.EvaluateStatus(planId, validFrom, validUntil, exactStartUtc));
        Assert.True(TenantCommercialValidityEvaluator.CanAuthenticate(
            TenantOperationalState.Activa, planId, validFrom, validUntil, exactStartUtc));

        // 2026-12-31 23:59:59.999 GMT-6 == 2027-01-01 05:59:59.999 UTC -> VALID (fin exclusivo aún no alcanzado)
        var justBeforeEndUtc = new DateTimeOffset(2027, 1, 1, 5, 59, 59, 999, TimeSpan.Zero);
        Assert.Equal(
            CommercialValidityStatus.Valid,
            TenantCommercialValidityEvaluator.EvaluateStatus(planId, validFrom, validUntil, justBeforeEndUtc));
        Assert.True(TenantCommercialValidityEvaluator.CanAuthenticate(
            TenantOperationalState.Activa, planId, validFrom, validUntil, justBeforeEndUtc));

        // 2027-01-01 00:00:00.000 GMT-6 == 2027-01-01 06:00:00.000 UTC -> EXPIRED
        var exactEndUtc = new DateTimeOffset(2027, 1, 1, 6, 0, 0, 0, TimeSpan.Zero);
        Assert.Equal(
            CommercialValidityStatus.Expired,
            TenantCommercialValidityEvaluator.EvaluateStatus(planId, validFrom, validUntil, exactEndUtc));
        Assert.False(TenantCommercialValidityEvaluator.CanAuthenticate(
            TenantOperationalState.Activa, planId, validFrom, validUntil, exactEndUtc));

        // SUSPENDIDA y PENDIENTE_ADMIN nunca autentican aunque tengan ventana VALID
        Assert.False(TenantCommercialValidityEvaluator.CanAuthenticate(
            TenantOperationalState.Suspendida, planId, validFrom, validUntil, exactStartUtc));
        Assert.False(TenantCommercialValidityEvaluator.CanAuthenticate(
            TenantOperationalState.PendienteAdmin, planId, validFrom, validUntil, exactStartUtc));
    }

    [Fact]
    public void TenantTryAssignCommercialConditions_AndTryUpdateQuota_EnforcePlanLimitsAndNoOp()
    {
        Assert.True(Plan.TryCreate("pro", "Plan Pro", 20, BaseUtc, out var planPro, out _));
        Assert.True(Plan.TryCreate("basico", "Plan Básico", 10, BaseUtc, out var planBasico, out _));

        Assert.True(Tenant.TryRegister(
            "clinica-dom-p07",
            "Clínica Dominio",
            "contacto@clinica-dom.test",
            15,
            BaseUtc,
            out var tenant,
            out _));

        // Rechazar fecha inválida (ValidUntil <= ValidFrom)
        Assert.False(tenant!.TryAssignCommercialConditions(
            planPro!,
            new DateOnly(2026, 12, 1),
            new DateOnly(2026, 12, 1),
            BaseUtc,
            out var badDateStatus,
            out _));
        Assert.Equal(TenantSubscriptionUpdateStatus.ValidationFailed, badDateStatus);

        // Asignación válida con cuota 15 <= 20
        Assert.True(tenant.TryAssignCommercialConditions(
            planPro!,
            new DateOnly(2026, 12, 1),
            new DateOnly(2027, 1, 1),
            BaseUtc.AddMinutes(5),
            out var assignStatus,
            out _));
        Assert.Equal(TenantSubscriptionUpdateStatus.Updated, assignStatus);
        var stampAfterAssign = tenant.ConcurrencyStamp;

        // No-op conserva UpdatedAtUtc y ConcurrencyStamp
        Assert.True(tenant.TryAssignCommercialConditions(
            planPro!,
            new DateOnly(2026, 12, 1),
            new DateOnly(2027, 1, 1),
            BaseUtc.AddMinutes(10),
            out var noOpStatus,
            out _));
        Assert.Equal(TenantSubscriptionUpdateStatus.NoChange, noOpStatus);
        Assert.Equal(stampAfterAssign, tenant.ConcurrencyStamp);
        Assert.Equal(BaseUtc.AddMinutes(5), tenant.UpdatedAtUtc);

        // Plan incompatible con cuota actual (15 > 10) -> rechazado sin reducir cuota
        Assert.False(tenant.TryAssignCommercialConditions(
            planBasico!,
            new DateOnly(2026, 12, 1),
            new DateOnly(2027, 1, 1),
            BaseUtc.AddMinutes(15),
            out var exceedStatus,
            out _));
        Assert.Equal(TenantSubscriptionUpdateStatus.QuotaExceedsPlanLimit, exceedStatus);
        Assert.Equal(15, tenant.MaxActiveAccounts);
        Assert.Equal(planPro!.Id, tenant.PlanId);

        // TryUpdateQuota por encima del límite del plan -> ExceedsPlanLimit
        Assert.False(tenant.TryUpdateQuota(21, BaseUtc.AddMinutes(20), out var quotaExceedStatus, out _, planPro.MaxActiveAccounts));
        Assert.Equal(TenantQuotaUpdateStatus.ExceedsPlanLimit, quotaExceedStatus);
        Assert.Equal(15, tenant.MaxActiveAccounts);

        // TryUpdateQuota hasta el límite del plan -> Updated; reducción sigue rechazada
        Assert.True(tenant.TryUpdateQuota(20, BaseUtc.AddMinutes(21), out var quotaOkStatus, out _, planPro.MaxActiveAccounts));
        Assert.Equal(TenantQuotaUpdateStatus.Updated, quotaOkStatus);
        Assert.False(tenant.TryUpdateQuota(18, BaseUtc.AddMinutes(22), out var reduceStatus, out _, planPro.MaxActiveAccounts));
        Assert.Equal(TenantQuotaUpdateStatus.ReductionNotSupported, reduceStatus);
    }
}
