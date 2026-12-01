using Saas.Platform.Api.Domain;
using Saas.Platform.Api.Features.Tenants.GetTenantById;
using Saas.Platform.Api.Persistence;

namespace Saas.Platform.Api.Features.Tenants.UpdateTenantAdminData;

public sealed record UpdateTenantAdminDataCommand(
    Guid TenantId,
    bool HasName,
    string? Name,
    bool HasContactEmail,
    string? ContactEmail,
    Guid ExpectedConcurrencyStamp);

public enum UpdateTenantAdminDataStatus
{
    Updated = 0,
    NoChange = 1,
    NotFound = 2,
    ValidationFailed = 3,
    ConcurrencyConflict = 4
}

public sealed record UpdateTenantAdminDataResult(
    UpdateTenantAdminDataStatus Status,
    TenantDetails? Tenant = null,
    IReadOnlyList<TenantValidationError>? ValidationErrors = null);

public sealed class UpdateTenantAdminDataHandler(
    PlatformDbContext dbContext,
    TimeProvider timeProvider)
{
    public async Task<UpdateTenantAdminDataResult> HandleAsync(
        UpdateTenantAdminDataCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (command.TenantId == Guid.Empty)
        {
            return new UpdateTenantAdminDataResult(UpdateTenantAdminDataStatus.NotFound);
        }

        var tenant = await TenantLifecyclePersistence.FindTenantForUpdateAsync(dbContext, command.TenantId, cancellationToken);
        if (tenant is null)
        {
            return new UpdateTenantAdminDataResult(UpdateTenantAdminDataStatus.NotFound);
        }

        if (!TenantLifecyclePersistence.TryBindExpectedStamp(dbContext, tenant, command.ExpectedConcurrencyStamp))
        {
            return new UpdateTenantAdminDataResult(UpdateTenantAdminDataStatus.ConcurrencyConflict);
        }

        var nowUtc = timeProvider.GetUtcNow();
        if (!tenant.TryUpdateAdministrativeData(
                command.HasName,
                command.Name,
                command.HasContactEmail,
                command.ContactEmail,
                nowUtc,
                out var changed,
                out var validationErrors))
        {
            return new UpdateTenantAdminDataResult(
                UpdateTenantAdminDataStatus.ValidationFailed,
                ValidationErrors: validationErrors);
        }

        if (changed && !await TenantLifecyclePersistence.TrySaveChangesWithConcurrencyAsync(dbContext, cancellationToken))
        {
            return new UpdateTenantAdminDataResult(UpdateTenantAdminDataStatus.ConcurrencyConflict);
        }

        var details = await TenantLifecyclePersistence.LoadDetailsAsync(dbContext, tenant, nowUtc, cancellationToken);
        return new UpdateTenantAdminDataResult(
            changed ? UpdateTenantAdminDataStatus.Updated : UpdateTenantAdminDataStatus.NoChange,
            details);
    }
}
