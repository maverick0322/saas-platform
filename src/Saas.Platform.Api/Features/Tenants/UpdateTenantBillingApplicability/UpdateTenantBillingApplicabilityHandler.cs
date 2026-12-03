using Saas.Platform.Api.Domain;
using Saas.Platform.Api.Features.Tenants.GetTenantById;
using Saas.Platform.Api.Persistence;

namespace Saas.Platform.Api.Features.Tenants.UpdateTenantBillingApplicability;

public sealed record UpdateTenantBillingApplicabilityCommand(
    Guid TenantId,
    bool? UsesBilling,
    Guid ExpectedConcurrencyStamp);

public enum UpdateTenantBillingApplicabilityStatus
{
    Updated = 0,
    NoChange = 1,
    NotFound = 2,
    ValidationFailed = 3,
    ConcurrencyConflict = 4
}

public sealed record UpdateTenantBillingApplicabilityResult(
    UpdateTenantBillingApplicabilityStatus Status,
    TenantDetails? Tenant = null,
    IReadOnlyList<TenantValidationError>? ValidationErrors = null);

public sealed class UpdateTenantBillingApplicabilityHandler(
    PlatformDbContext dbContext,
    TimeProvider timeProvider)
{
    public async Task<UpdateTenantBillingApplicabilityResult> HandleAsync(
        UpdateTenantBillingApplicabilityCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (command.TenantId == Guid.Empty)
        {
            return new UpdateTenantBillingApplicabilityResult(UpdateTenantBillingApplicabilityStatus.NotFound);
        }

        if (command.UsesBilling is null)
        {
            return new UpdateTenantBillingApplicabilityResult(
                UpdateTenantBillingApplicabilityStatus.ValidationFailed,
                ValidationErrors:
                [
                    new TenantValidationError(
                        nameof(Tenant.UsesBilling),
                        "required",
                        "UsesBilling is required.")
                ]);
        }

        var tenant = await TenantLifecyclePersistence.FindTenantForUpdateAsync(dbContext, command.TenantId, cancellationToken);
        if (tenant is null)
        {
            return new UpdateTenantBillingApplicabilityResult(UpdateTenantBillingApplicabilityStatus.NotFound);
        }

        if (!TenantLifecyclePersistence.TryBindExpectedStamp(dbContext, tenant, command.ExpectedConcurrencyStamp))
        {
            return new UpdateTenantBillingApplicabilityResult(UpdateTenantBillingApplicabilityStatus.ConcurrencyConflict);
        }

        var nowUtc = timeProvider.GetUtcNow();
        tenant.UpdateBillingApplicability(command.UsesBilling.Value, nowUtc, out var changed);

        if (changed && !await TenantLifecyclePersistence.TrySaveChangesWithConcurrencyAsync(dbContext, cancellationToken))
        {
            return new UpdateTenantBillingApplicabilityResult(UpdateTenantBillingApplicabilityStatus.ConcurrencyConflict);
        }

        var details = await TenantLifecyclePersistence.LoadDetailsAsync(dbContext, tenant, nowUtc, cancellationToken);
        return new UpdateTenantBillingApplicabilityResult(
            changed ? UpdateTenantBillingApplicabilityStatus.Updated : UpdateTenantBillingApplicabilityStatus.NoChange,
            details);
    }
}
