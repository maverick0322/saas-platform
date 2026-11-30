namespace Saas.Platform.Api.Features.Bi;

public static class BiAggregateStatuses
{
    public const string Available = "AVAILABLE";
    public const string Unavailable = "UNAVAILABLE";
    public const string NotApplicable = "NOT_APPLICABLE";
}

public sealed record BiAggregateEnvelope<TData>(
    string KpiKey,
    string Status,
    TData Data,
    string EvaluatedAt);

public sealed record OperationalStateCountItem(
    string OperationalState,
    long Count);

public sealed record TenantsByOperationalStateAggregateData(
    long TotalTenants,
    IReadOnlyList<OperationalStateCountItem> ByOperationalState);

public sealed record PlanContractedCapacityItem(
    Guid PlanId,
    string PlanCode,
    string PlanName,
    int PlanMaxActiveAccounts,
    long TenantCount,
    long TotalEffectiveMaxActiveAccounts);

public sealed record TenantContractedCapacityItem(
    Guid TenantId,
    string PublicId,
    string Name,
    string OperationalState,
    bool HasPlan,
    Guid? PlanId,
    string? PlanCode,
    string? PlanName,
    int? PlanMaxActiveAccounts,
    bool HasApplicableQuota,
    int? EffectiveMaxActiveAccounts,
    DateOnly? ValidFrom,
    DateOnly? ValidUntil,
    string CommercialValidityStatus,
    bool MayAuthenticate);

public sealed record ContractedCapacityAggregateData(
    long TotalTenants,
    long TenantsWithPlan,
    long TenantsWithoutPlan,
    long TenantsWithApplicableQuota,
    long TenantsWithoutApplicableQuota,
    long TotalEffectiveMaxActiveAccounts,
    IReadOnlyList<PlanContractedCapacityItem> ByPlan,
    IReadOnlyList<TenantContractedCapacityItem> Tenants);
