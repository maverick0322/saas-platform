using System.Globalization;

namespace Saas.Platform.Api.Domain;

public enum CommercialValidityStatus
{
    NotAssigned = 0,
    NotStarted = 1,
    Valid = 2,
    Expired = 3
}

public static class CommercialValidityStatusExtensions
{
    public const string NotAssignedCode = "NOT_ASSIGNED";
    public const string NotStartedCode = "NOT_STARTED";
    public const string ValidCode = "VALID";
    public const string ExpiredCode = "EXPIRED";

    public static string ToCode(this CommercialValidityStatus status) => status switch
    {
        CommercialValidityStatus.NotAssigned => NotAssignedCode,
        CommercialValidityStatus.NotStarted => NotStartedCode,
        CommercialValidityStatus.Valid => ValidCode,
        CommercialValidityStatus.Expired => ExpiredCode,
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "Unsupported commercial validity status.")
    };
}

/// <summary>
/// Evaluación determinista de vigencia comercial sobre calendario GMT-6 fijo con inicio inclusivo
/// y fin exclusivo: [ValidFrom, ValidUntil).
/// </summary>
public static class TenantCommercialValidityEvaluator
{
    public static readonly TimeSpan GmtMinus6Offset = TimeSpan.FromHours(-6);

    public static DateTimeOffset ToGmtMinus6(DateTimeOffset utcInstant) =>
        utcInstant.ToUniversalTime().ToOffset(GmtMinus6Offset);

    public static DateOnly GetGmtMinus6Date(DateTimeOffset utcInstant) =>
        DateOnly.FromDateTime(ToGmtMinus6(utcInstant).DateTime);

    public static string FormatGmtMinus6Iso(DateTimeOffset utcInstant) =>
        ToGmtMinus6(utcInstant).ToString("O", CultureInfo.InvariantCulture);

    public static CommercialValidityStatus EvaluateStatus(
        Guid? planId,
        DateOnly? validFrom,
        DateOnly? validUntil,
        DateTimeOffset utcNow)
    {
        if (!planId.HasValue || !validFrom.HasValue || !validUntil.HasValue)
        {
            return CommercialValidityStatus.NotAssigned;
        }

        var gmtMinus6Date = GetGmtMinus6Date(utcNow);
        if (gmtMinus6Date < validFrom.Value)
        {
            return CommercialValidityStatus.NotStarted;
        }

        if (gmtMinus6Date >= validUntil.Value)
        {
            return CommercialValidityStatus.Expired;
        }

        return CommercialValidityStatus.Valid;
    }

    public static bool CanAuthenticate(
        TenantOperationalState operationalState,
        Guid? planId,
        DateOnly? validFrom,
        DateOnly? validUntil,
        DateTimeOffset utcNow) =>
        operationalState == TenantOperationalState.Activa
        && EvaluateStatus(planId, validFrom, validUntil, utcNow) == CommercialValidityStatus.Valid;
}
