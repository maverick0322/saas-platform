using Microsoft.EntityFrameworkCore;
using Saas.Platform.Api.Domain;
using Saas.Platform.Api.Persistence;

namespace Saas.Platform.Api.Features.Bi;

/// <summary>
/// Agregado propietario de Platform para BI (CU-16): capacidad contratada efectiva por clínica y plan.
/// No consulta Identity ni atribuye ocupación cero; BI compone ocupación contra las fuentes de Identity.
/// </summary>
public sealed class GetContractedCapacityAggregateHandler(
    PlatformDbContext dbContext,
    TimeProvider timeProvider)
{
    public const string KpiKey = "platform.contracted_capacity";

    public async Task<BiAggregateEnvelope<ContractedCapacityAggregateData>> HandleAsync(
        CancellationToken cancellationToken)
    {
        var utcNow = timeProvider.GetUtcNow();

        var rows = await dbContext.Tenants
            .AsNoTracking()
            .GroupJoin(
                dbContext.Plans.AsNoTracking(),
                tenant => tenant.PlanId,
                plan => plan.Id,
                (tenant, plans) => new { tenant, plans })
            .SelectMany(
                joined => joined.plans.DefaultIfEmpty(),
                (joined, plan) => new
                {
                    joined.tenant.Id,
                    joined.tenant.PublicId,
                    joined.tenant.Name,
                    joined.tenant.OperationalState,
                    joined.tenant.PlanId,
                    PlanCode = plan != null ? plan.Code : null,
                    PlanName = plan != null ? plan.Name : null,
                    PlanMaxActiveAccounts = plan != null ? (int?)plan.MaxActiveAccounts : null,
                    joined.tenant.MaxActiveAccounts,
                    joined.tenant.ValidFrom,
                    joined.tenant.ValidUntil
                })
            .OrderBy(row => row.PublicId)
            .ThenBy(row => row.Id)
            .ToListAsync(cancellationToken);

        var tenantItems = new List<TenantContractedCapacityItem>(rows.Count);
        var planBuckets = new Dictionary<Guid, PlanAccumulator>();
        long tenantsWithPlan = 0;
        long tenantsWithoutPlan = 0;
        long tenantsWithApplicableQuota = 0;
        long tenantsWithoutApplicableQuota = 0;
        long totalEffectiveQuota = 0;

        foreach (var row in rows)
        {
            var hasPlan = row.PlanId.HasValue && row.PlanCode is not null;
            var hasApplicableQuota = row.MaxActiveAccounts is >= Tenant.MinMaxActiveAccounts;
            var validity = TenantCommercialValidityEvaluator.EvaluateStatus(
                row.PlanId,
                row.ValidFrom,
                row.ValidUntil,
                utcNow);
            var mayAuthenticate = TenantCommercialValidityEvaluator.CanAuthenticate(
                row.OperationalState,
                row.PlanId,
                row.ValidFrom,
                row.ValidUntil,
                utcNow);

            if (hasPlan)
            {
                tenantsWithPlan++;
                var planId = row.PlanId!.Value;
                if (!planBuckets.TryGetValue(planId, out var bucket))
                {
                    bucket = new PlanAccumulator(planId, row.PlanCode!, row.PlanName!, row.PlanMaxActiveAccounts!.Value);
                    planBuckets[planId] = bucket;
                }

                bucket.TenantCount++;
                if (hasApplicableQuota)
                {
                    bucket.TotalEffectiveQuota += row.MaxActiveAccounts!.Value;
                }
            }
            else
            {
                tenantsWithoutPlan++;
            }

            if (hasApplicableQuota)
            {
                tenantsWithApplicableQuota++;
                totalEffectiveQuota += row.MaxActiveAccounts!.Value;
            }
            else
            {
                tenantsWithoutApplicableQuota++;
            }

            tenantItems.Add(new TenantContractedCapacityItem(
                row.Id,
                row.PublicId,
                row.Name,
                row.OperationalState.ToCode(),
                hasPlan,
                row.PlanId,
                row.PlanCode,
                row.PlanName,
                row.PlanMaxActiveAccounts,
                hasApplicableQuota,
                row.MaxActiveAccounts,
                row.ValidFrom,
                row.ValidUntil,
                validity.ToCode(),
                mayAuthenticate));
        }

        var byPlan = planBuckets.Values
            .OrderBy(bucket => bucket.PlanCode, StringComparer.Ordinal)
            .Select(bucket => new PlanContractedCapacityItem(
                bucket.PlanId,
                bucket.PlanCode,
                bucket.PlanName,
                bucket.PlanMaxActiveAccounts,
                bucket.TenantCount,
                bucket.TotalEffectiveQuota))
            .ToArray();

        return new BiAggregateEnvelope<ContractedCapacityAggregateData>(
            KpiKey,
            BiAggregateStatuses.Available,
            new ContractedCapacityAggregateData(
                rows.Count,
                tenantsWithPlan,
                tenantsWithoutPlan,
                tenantsWithApplicableQuota,
                tenantsWithoutApplicableQuota,
                totalEffectiveQuota,
                byPlan,
                tenantItems),
            TenantCommercialValidityEvaluator.FormatGmtMinus6Iso(utcNow));
    }

    private sealed class PlanAccumulator(
        Guid planId,
        string planCode,
        string planName,
        int planMaxActiveAccounts)
    {
        public Guid PlanId { get; } = planId;
        public string PlanCode { get; } = planCode;
        public string PlanName { get; } = planName;
        public int PlanMaxActiveAccounts { get; } = planMaxActiveAccounts;
        public long TenantCount { get; set; }
        public long TotalEffectiveQuota { get; set; }
    }
}
