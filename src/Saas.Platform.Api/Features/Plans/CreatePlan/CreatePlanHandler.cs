using Microsoft.EntityFrameworkCore;
using Npgsql;
using Saas.Platform.Api.Domain;
using Saas.Platform.Api.Persistence;

namespace Saas.Platform.Api.Features.Plans.CreatePlan;

public sealed record CreatePlanCommand(
    string? Code,
    string? Name,
    int? MaxActiveAccounts);

public enum CreatePlanStatus
{
    Created = 0,
    ValidationFailed = 1,
    CodeConflict = 2
}

public sealed record PlanSummary(
    Guid Id,
    string Code,
    string Name,
    int MaxActiveAccounts,
    DateTimeOffset CreatedAtUtc);

public sealed record CreatePlanResult(
    CreatePlanStatus Status,
    PlanSummary? Plan = null,
    IReadOnlyList<TenantValidationError>? ValidationErrors = null,
    Guid? ExistingPlanId = null);

public sealed class CreatePlanHandler(
    PlatformDbContext dbContext,
    TimeProvider timeProvider)
{
    public async Task<CreatePlanResult> HandleAsync(
        CreatePlanCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (!Plan.TryCreate(
                command.Code,
                command.Name,
                command.MaxActiveAccounts,
                timeProvider.GetUtcNow(),
                out var plan,
                out var errors)
            || plan is null)
        {
            return new CreatePlanResult(CreatePlanStatus.ValidationFailed, ValidationErrors: errors);
        }

        dbContext.Plans.Add(plan);

        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (IsUniquePlanCodeViolation(ex))
        {
            dbContext.Entry(plan).State = EntityState.Detached;
            var existingPlanId = await dbContext.Plans
                .AsNoTracking()
                .Where(existing => existing.Code == plan.Code)
                .Select(existing => (Guid?)existing.Id)
                .SingleOrDefaultAsync(cancellationToken);

            return new CreatePlanResult(CreatePlanStatus.CodeConflict, ExistingPlanId: existingPlanId);
        }

        return new CreatePlanResult(
            CreatePlanStatus.Created,
            new PlanSummary(plan.Id, plan.Code, plan.Name, plan.MaxActiveAccounts, plan.CreatedAtUtc));
    }

    private static bool IsUniquePlanCodeViolation(DbUpdateException exception) =>
        exception.InnerException is PostgresException pgEx
        && string.Equals(pgEx.SqlState, PostgresErrorCodes.UniqueViolation, StringComparison.Ordinal)
        && string.Equals(pgEx.ConstraintName, "ux_plans_code", StringComparison.Ordinal);
}
