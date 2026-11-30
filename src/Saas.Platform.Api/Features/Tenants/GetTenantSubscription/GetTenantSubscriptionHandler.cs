using Microsoft.EntityFrameworkCore;
using Saas.Platform.Api.Domain;
using Saas.Platform.Api.Persistence;

namespace Saas.Platform.Api.Features.Tenants.GetTenantSubscription;

public sealed record GetTenantSubscriptionQuery(Guid TenantId);

public sealed record TenantSubscriptionDetails(
    Guid TenantId,
    string PublicId,
    TenantOperationalState OperationalState,
    string OperationalStateCode,
    int? EffectiveMaxActiveAccounts,
    Guid? PlanId,
    string? PlanCode,
    string? PlanName,
    int? PlanMaxActiveAccounts,
    DateOnly? ValidFrom,
    DateOnly? ValidUntil,
    CommercialValidityStatus CommercialValidityStatus,
    string CommercialValidityStatusCode,
    bool MayAuthenticate,
    string EvaluatedAtGmt6,
    DateTimeOffset UpdatedAtUtc,
    Guid ConcurrencyStamp);

public sealed class GetTenantSubscriptionHandler(
    PlatformDbContext dbContext,
    TimeProvider timeProvider)
{
    public async Task<TenantSubscriptionDetails?> HandleAsync(
        GetTenantSubscriptionQuery query,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);

        if (query.TenantId == Guid.Empty)
        {
            return null;
        }

        var row = await dbContext.Tenants
            .AsNoTracking()
            .Where(tenant => tenant.Id == query.TenantId)
            .GroupJoin(
                dbContext.Plans.AsNoTracking(),
                tenant => tenant.PlanId,
                plan => plan.Id,
                (tenant, plans) => new { tenant, plans })
            .SelectMany(
                joined => joined.plans.DefaultIfEmpty(),
                (joined, plan) => new { Tenant = joined.tenant, Plan = plan })
            .SingleOrDefaultAsync(cancellationToken);

        if (row is null)
        {
            return null;
        }

        return TenantSubscriptionMapper.Map(row.Tenant, row.Plan, timeProvider.GetUtcNow());
    }
}

internal static class TenantSubscriptionMapper
{
    public static TenantSubscriptionDetails Map(Tenant tenant, Plan? plan, DateTimeOffset evaluatedAtUtc)
    {
        var validity = tenant.EvaluateCommercialValidity(evaluatedAtUtc);
        var mayAuthenticate = tenant.CanAuthenticateAt(evaluatedAtUtc);

        return new TenantSubscriptionDetails(
            TenantId: tenant.Id,
            PublicId: tenant.PublicId,
            OperationalState: tenant.OperationalState,
            OperationalStateCode: tenant.OperationalState.ToCode(),
            EffectiveMaxActiveAccounts: tenant.MaxActiveAccounts,
            PlanId: tenant.PlanId,
            PlanCode: plan?.Code,
            PlanName: plan?.Name,
            PlanMaxActiveAccounts: plan?.MaxActiveAccounts,
            ValidFrom: tenant.ValidFrom,
            ValidUntil: tenant.ValidUntil,
            CommercialValidityStatus: validity,
            CommercialValidityStatusCode: validity.ToCode(),
            MayAuthenticate: mayAuthenticate,
            EvaluatedAtGmt6: TenantCommercialValidityEvaluator.FormatGmtMinus6Iso(evaluatedAtUtc),
            UpdatedAtUtc: tenant.UpdatedAtUtc,
            ConcurrencyStamp: tenant.ConcurrencyStamp);
    }
}
