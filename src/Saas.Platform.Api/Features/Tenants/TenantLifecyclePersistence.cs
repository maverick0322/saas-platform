using Microsoft.EntityFrameworkCore;
using Saas.Platform.Api.Domain;
using Saas.Platform.Api.Features.Tenants.GetTenantById;
using Saas.Platform.Api.Persistence;

namespace Saas.Platform.Api.Features.Tenants;

/// <summary>
/// Utilidad compartida de carga, control optimista por <see cref="Tenant.ConcurrencyStamp"/>
/// y proyección administrativa de ciclo de vida sin duplicación entre slices.
/// </summary>
internal static class TenantLifecyclePersistence
{
    public static Task<Tenant?> FindTenantForUpdateAsync(
        PlatformDbContext dbContext,
        Guid tenantId,
        CancellationToken cancellationToken) =>
        dbContext.Tenants.SingleOrDefaultAsync(tenant => tenant.Id == tenantId, cancellationToken);

    public static Task<TenantProvisioningOperation?> FindReadOnlyOperationAsync(
        PlatformDbContext dbContext,
        Guid tenantId,
        CancellationToken cancellationToken) =>
        dbContext.TenantProvisioningOperations
            .AsNoTracking()
            .SingleOrDefaultAsync(op => op.TenantId == tenantId, cancellationToken);

    public static bool TryBindExpectedStamp(
        PlatformDbContext dbContext,
        Tenant tenant,
        Guid expectedConcurrencyStamp)
    {
        if (expectedConcurrencyStamp == Guid.Empty || tenant.ConcurrencyStamp != expectedConcurrencyStamp)
        {
            return false;
        }

        dbContext.Entry(tenant).Property(t => t.ConcurrencyStamp).OriginalValue = expectedConcurrencyStamp;
        return true;
    }

    public static async Task<bool> TrySaveChangesWithConcurrencyAsync(
        PlatformDbContext dbContext,
        CancellationToken cancellationToken)
    {
        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            return false;
        }
    }

    public static Task<Plan?> FindPlanByIdAsync(
        PlatformDbContext dbContext,
        Guid planId,
        CancellationToken cancellationToken) =>
        dbContext.Plans
            .AsNoTracking()
            .SingleOrDefaultAsync(plan => plan.Id == planId, cancellationToken);

    public static async Task<TenantDetails> LoadDetailsAsync(
        PlatformDbContext dbContext,
        Tenant tenant,
        DateTimeOffset evaluatedAtUtc,
        CancellationToken cancellationToken)
    {
        var operation = await FindReadOnlyOperationAsync(dbContext, tenant.Id, cancellationToken);
        return TenantDetailsMapper.Map(tenant, operation, evaluatedAtUtc);
    }
}
