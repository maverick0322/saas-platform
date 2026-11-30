using Microsoft.EntityFrameworkCore;
using Saas.Platform.Api.Domain;
using Saas.Platform.Api.Persistence;

namespace Saas.Platform.Api.Features.Bi;

/// <summary>
/// Agregado propietario de Platform para BI (CU-16): conteo de clínicas por estado operativo
/// sin reclasificar clínicas ACTIVAS vencidas ni consultar microservicios externos.
/// </summary>
public sealed class GetTenantsByOperationalStateAggregateHandler(
    PlatformDbContext dbContext,
    TimeProvider timeProvider)
{
    public const string KpiKey = "platform.tenants_by_operational_state";

    public async Task<BiAggregateEnvelope<TenantsByOperationalStateAggregateData>> HandleAsync(
        CancellationToken cancellationToken)
    {
        var grouped = await dbContext.Tenants
            .AsNoTracking()
            .GroupBy(tenant => tenant.OperationalState)
            .Select(group => new
            {
                State = group.Key,
                Count = group.LongCount()
            })
            .ToListAsync(cancellationToken);

        var countByState = grouped.ToDictionary(item => item.State, item => item.Count);

        IReadOnlyList<OperationalStateCountItem> orderedCounts =
        [
            new(TenantOperationalStateExtensions.PendienteAdminCode, countByState.GetValueOrDefault(TenantOperationalState.PendienteAdmin)),
            new(TenantOperationalStateExtensions.ActivaCode, countByState.GetValueOrDefault(TenantOperationalState.Activa)),
            new(TenantOperationalStateExtensions.SuspendidaCode, countByState.GetValueOrDefault(TenantOperationalState.Suspendida))
        ];

        var totalTenants = orderedCounts.Sum(item => item.Count);
        var evaluatedAt = TenantCommercialValidityEvaluator.FormatGmtMinus6Iso(timeProvider.GetUtcNow());

        return new BiAggregateEnvelope<TenantsByOperationalStateAggregateData>(
            KpiKey,
            BiAggregateStatuses.Available,
            new TenantsByOperationalStateAggregateData(totalTenants, orderedCounts),
            evaluatedAt);
    }
}
