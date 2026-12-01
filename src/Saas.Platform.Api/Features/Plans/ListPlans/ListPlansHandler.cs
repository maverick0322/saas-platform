using Microsoft.EntityFrameworkCore;
using Saas.Platform.Api.Features.Plans.CreatePlan;
using Saas.Platform.Api.Persistence;

namespace Saas.Platform.Api.Features.Plans.ListPlans;

public sealed record ListPlansResult(IReadOnlyList<PlanSummary> Items);

public sealed class ListPlansHandler(PlatformDbContext dbContext)
{
    public async Task<ListPlansResult> HandleAsync(CancellationToken cancellationToken)
    {
        var items = await dbContext.Plans
            .AsNoTracking()
            .OrderBy(plan => plan.Name)
            .ThenBy(plan => plan.Code)
            .ThenBy(plan => plan.Id)
            .Select(plan => new PlanSummary(
                plan.Id,
                plan.Code,
                plan.Name,
                plan.MaxActiveAccounts,
                plan.CreatedAtUtc))
            .ToListAsync(cancellationToken);

        return new ListPlansResult(items);
    }
}
