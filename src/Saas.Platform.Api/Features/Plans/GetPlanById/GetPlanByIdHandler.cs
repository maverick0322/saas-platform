using Microsoft.EntityFrameworkCore;
using Saas.Platform.Api.Features.Plans.CreatePlan;
using Saas.Platform.Api.Persistence;

namespace Saas.Platform.Api.Features.Plans.GetPlanById;

public sealed record GetPlanByIdQuery(Guid PlanId);

public sealed class GetPlanByIdHandler(PlatformDbContext dbContext)
{
    public async Task<PlanSummary?> HandleAsync(
        GetPlanByIdQuery query,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);

        if (query.PlanId == Guid.Empty)
        {
            return null;
        }

        return await dbContext.Plans
            .AsNoTracking()
            .Where(plan => plan.Id == query.PlanId)
            .Select(plan => new PlanSummary(
                plan.Id,
                plan.Code,
                plan.Name,
                plan.MaxActiveAccounts,
                plan.CreatedAtUtc))
            .SingleOrDefaultAsync(cancellationToken);
    }
}
