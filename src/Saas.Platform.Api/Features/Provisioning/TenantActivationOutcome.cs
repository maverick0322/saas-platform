namespace Saas.Platform.Api.Features.Provisioning;

public enum TenantActivationStatus
{
    Activated = 0,
    AlreadyCompleted = 1,
    LeaseLost = 2,
    PrerequisiteUnmet = 3,
    IncompatibleState = 4,
    TransientFailure = 5,
    UncertainCommit = 6
}

public sealed record TenantActivationResult(
    TenantActivationStatus Status,
    DateTimeOffset? CompletedAtUtc = null,
    string? ErrorCode = null,
    string? ErrorSummary = null)
{
    public bool Succeeded =>
        Status is TenantActivationStatus.Activated or TenantActivationStatus.AlreadyCompleted;

    public static TenantActivationResult Activated(DateTimeOffset completedAtUtc) =>
        new(TenantActivationStatus.Activated, completedAtUtc);

    public static TenantActivationResult AlreadyCompleted(DateTimeOffset completedAtUtc) =>
        new(TenantActivationStatus.AlreadyCompleted, completedAtUtc);

    public static TenantActivationResult LeaseLost() =>
        new(TenantActivationStatus.LeaseLost);

    public static TenantActivationResult PrerequisiteUnmet(string errorCode, string errorSummary) =>
        new(TenantActivationStatus.PrerequisiteUnmet, null, errorCode, errorSummary);

    public static TenantActivationResult IncompatibleState(string errorCode, string errorSummary) =>
        new(TenantActivationStatus.IncompatibleState, null, errorCode, errorSummary);

    public static TenantActivationResult TransientFailure(string errorCode, string errorSummary) =>
        new(TenantActivationStatus.TransientFailure, null, errorCode, errorSummary);

    public static TenantActivationResult UncertainCommit(string errorCode, string errorSummary) =>
        new(TenantActivationStatus.UncertainCommit, null, errorCode, errorSummary);
}
