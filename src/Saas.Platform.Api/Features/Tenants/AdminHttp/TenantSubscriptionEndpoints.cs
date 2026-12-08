using Saas.Platform.Api.Domain;
using Saas.Platform.Api.Features.Audit;
using Saas.Platform.Api.Features.Tenants.GetTenantSubscription;
using Saas.Platform.Api.Features.Tenants.UpsertTenantSubscription;

namespace Saas.Platform.Api.Features.Tenants.AdminHttp;

internal static class TenantSubscriptionEndpoints
{
    public static IEndpointRouteBuilder MapAdminTenantSubscriptionEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/v1/tenants/{tenantId}/subscription")
            .RequireAuthorization(AdminAuthPolicies.SuperAdmin);

        group.MapGet(string.Empty, GetTenantSubscriptionAsync).AddEndpointFilter(TenantAdminEndpoints.VerifyAdminReadAsync);
        group.MapPut(string.Empty, UpsertTenantSubscriptionAsync);

        return endpoints;
    }

    private static async Task GetTenantSubscriptionAsync(
        string tenantId,
        HttpContext httpContext,
        GetTenantSubscriptionHandler handler,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var parsedTenantId = await TenantAdminEndpoints.TryParseTenantRouteIdAsync(tenantId, httpContext);
        if (parsedTenantId is null)
        {
            return;
        }

        TenantSubscriptionDetails? details;
        try
        {
            details = await handler.HandleAsync(new GetTenantSubscriptionQuery(parsedTenantId.Value), cancellationToken);
        }
        catch (Exception ex) when (DatabaseExceptionClassifier.IsPostgreSqlUnavailable(ex))
        {
            loggerFactory.CreateLogger("TenantSubscriptionEndpoints").LogWarning(
                "PostgreSQL unavailable while querying subscription for tenant {TenantId} (TraceId={TraceId}).",
                parsedTenantId.Value,
                AdminProblemDetailsWriter.ResolveTraceId(httpContext));
            await AdminProblemDetailsWriter.WriteServiceUnavailableAsync(httpContext);
            return;
        }

        if (details is null)
        {
            await AdminProblemDetailsWriter.WriteNotFoundAsync(httpContext);
            return;
        }

        await WriteSubscriptionResponseAsync(httpContext, StatusCodes.Status200OK, details, cancellationToken);
    }

    private static async Task UpsertTenantSubscriptionAsync(
        string tenantId,
        HttpContext httpContext,
        IIdentityAccountVerifier identityVerifier,
        UpsertTenantSubscriptionHandler handler,
        GovernanceAuditService auditService,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var parsedTenantId = await TenantAdminEndpoints.TryParseTenantRouteIdAsync(tenantId, httpContext);
        if (parsedTenantId is null)
        {
            return;
        }

        var (versionValid, expectedStamp) = await TenantAdminEndpoints.TryParseExpectedTenantVersionAsync(httpContext);
        if (!versionValid)
        {
            return;
        }

        var (authorized, actorSubjectId) = await TenantAdminEndpoints.TryAuthorizeMutationAsync(
            httpContext,
            identityVerifier,
            cancellationToken);
        if (!authorized)
        {
            return;
        }

        var (parseSuccess, requestModel, parseErrors) = await TenantAdminEndpoints.TryReadJsonRequestAsync<UpsertTenantSubscriptionHttpRequest>(
            httpContext.Request,
            "The request body must be a valid JSON object matching UpsertTenantSubscriptionRequest.",
            cancellationToken);
        if (!parseSuccess || requestModel is null)
        {
            await AdminProblemDetailsWriter.WriteValidationAsync(
                httpContext,
                "https://vital.internal/problems/invalid-request-body",
                "Invalid request body",
                "The request body must be a valid JSON object matching UpsertTenantSubscriptionRequest.",
                "INVALID_REQUEST_BODY",
                parseErrors);
            return;
        }

        if (!requestModel.PlanId.HasValue || requestModel.PlanId.Value == Guid.Empty)
        {
            await TenantAdminEndpoints.WriteValidationErrorsAsync(
                httpContext,
                "https://vital.internal/problems/validation-error",
                "Validation failed",
                "One or more validation errors occurred while updating tenant commercial conditions.",
                "VALIDATION_ERROR",
                [new TenantValidationError("PlanId", "required", "A non-empty PlanId UUID is required.")]);
            return;
        }

        var logger = loggerFactory.CreateLogger("TenantSubscriptionEndpoints");
        var traceId = AdminProblemDetailsWriter.ResolveTraceId(httpContext);

        UpsertTenantSubscriptionResult result;
        try
        {
            result = await handler.HandleAsync(
                new UpsertTenantSubscriptionCommand(
                    parsedTenantId.Value,
                    requestModel.PlanId.Value,
                    requestModel.ValidFrom,
                    requestModel.ValidUntil,
                    expectedStamp),
                cancellationToken);
        }
        catch (Exception ex) when (DatabaseExceptionClassifier.IsPostgreSqlUnavailable(ex))
        {
            logger.LogWarning(
                "PostgreSQL unavailable during administrative operation={OperationType} ActorSubjectId={ActorSubjectId} TenantId={TenantId} TraceId={TraceId}.",
                "UpsertTenantSubscription",
                actorSubjectId,
                parsedTenantId.Value,
                traceId);
            await AdminProblemDetailsWriter.WriteServiceUnavailableAsync(httpContext);
            return;
        }

        switch (result.Status)
        {
            case UpsertTenantSubscriptionStatus.Updated or UpsertTenantSubscriptionStatus.NoChange when result.Subscription is not null:
                logger.LogInformation(
                    "Administrative subscription operation={OperationType} Outcome={Outcome} ActorSubjectId={ActorSubjectId} TenantId={TenantId} PlanId={PlanId} ValidFrom={ValidFrom} ValidUntil={ValidUntil} CommercialValidityStatus={CommercialValidityStatus} TraceId={TraceId} TimestampUtc={TimestampUtc}.",
                    "UpsertTenantSubscription",
                    result.Status.ToString(),
                    actorSubjectId,
                    parsedTenantId.Value,
                    result.Subscription.PlanId,
                    result.Subscription.ValidFrom,
                    result.Subscription.ValidUntil,
                    result.Subscription.CommercialValidityStatusCode,
                    traceId,
                    result.Subscription.UpdatedAtUtc);
                if (result.Status == UpsertTenantSubscriptionStatus.Updated)
                {
                    await auditService.RecordAsync(
                        parsedTenantId.Value,
                        null,
                        null,
                        "TENANT_SUBSCRIPTION_UPDATED",
                        actorSubjectId,
                        $"Vigencia comercial actualizada ({result.Subscription.ValidFrom} a {result.Subscription.ValidUntil}).",
                        cancellationToken);
                }
                await WriteSubscriptionResponseAsync(httpContext, StatusCodes.Status200OK, result.Subscription, cancellationToken);
                return;

            case UpsertTenantSubscriptionStatus.ValidationFailed when result.ValidationErrors is not null:
                await TenantAdminEndpoints.WriteValidationErrorsAsync(
                    httpContext,
                    "https://vital.internal/problems/validation-error",
                    "Validation failed",
                    "One or more validation errors occurred while updating tenant commercial conditions.",
                    "VALIDATION_ERROR",
                    result.ValidationErrors);
                return;

            case UpsertTenantSubscriptionStatus.TenantNotFound:
                await AdminProblemDetailsWriter.WriteNotFoundAsync(httpContext);
                return;

            case UpsertTenantSubscriptionStatus.PlanNotFound:
                await AdminProblemDetailsWriter.WritePlanNotFoundAsync(httpContext);
                return;

            case UpsertTenantSubscriptionStatus.QuotaExceedsPlanLimit:
                await AdminProblemDetailsWriter.WriteQuotaExceedsPlanLimitAsync(
                    httpContext,
                    result.ValidationErrors is { Count: > 0 }
                        ? result.ValidationErrors[0].Message
                        : "Current tenant quota exceeds the selected plan capacity.");
                return;

            case UpsertTenantSubscriptionStatus.InvalidTenantQuota:
                await AdminProblemDetailsWriter.WriteInvalidTenantQuotaAsync(
                    httpContext,
                    result.ValidationErrors is { Count: > 0 }
                        ? result.ValidationErrors[0].Message
                        : "A positive tenant quota is required before assigning a plan.");
                return;

            case UpsertTenantSubscriptionStatus.ConcurrencyConflict:
                logger.LogWarning(
                    "Administrative subscription operation={OperationType} Outcome={Outcome} ActorSubjectId={ActorSubjectId} TenantId={TenantId} TraceId={TraceId}.",
                    "UpsertTenantSubscription",
                    "ConcurrencyConflict",
                    actorSubjectId,
                    parsedTenantId.Value,
                    traceId);
                await AdminProblemDetailsWriter.WriteConcurrencyConflictAsync(httpContext);
                return;

            default:
                await AdminProblemDetailsWriter.WriteInternalErrorAsync(httpContext);
                return;
        }
    }

    private static async Task WriteSubscriptionResponseAsync(
        HttpContext httpContext,
        int statusCode,
        TenantSubscriptionDetails details,
        CancellationToken cancellationToken)
    {
        if (details.ConcurrencyStamp != Guid.Empty)
        {
            httpContext.Response.Headers[TenantAdminEndpoints.TenantVersionResponseHeader] = details.ConcurrencyStamp.ToString("D");
        }

        var responseBody = new TenantSubscriptionHttpResponse(
            details.TenantId,
            details.PublicId,
            details.OperationalStateCode,
            details.EffectiveMaxActiveAccounts,
            details.PlanId,
            details.PlanCode,
            details.PlanName,
            details.PlanMaxActiveAccounts,
            details.ValidFrom,
            details.ValidUntil,
            details.CommercialValidityStatusCode,
            details.MayAuthenticate,
            details.EvaluatedAtGmt6,
            details.UpdatedAtUtc);

        httpContext.Response.StatusCode = statusCode;
        await httpContext.Response.WriteAsJsonAsync(
            responseBody,
            AdminHttpJsonOptions.Default,
            "application/json; charset=utf-8",
            cancellationToken);
    }
}
