using Microsoft.AspNetCore.Mvc;
using Saas.Platform.Api.Domain;
using Saas.Platform.Api.Features.Audit;
using Saas.Platform.Api.Features.Plans.CreatePlan;
using Saas.Platform.Api.Features.Plans.GetPlanById;
using Saas.Platform.Api.Features.Plans.ListPlans;

namespace Saas.Platform.Api.Features.Tenants.AdminHttp;

internal static class PlanAdminEndpoints
{
    public static IEndpointRouteBuilder MapAdminPlanEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/v1/plans")
            .RequireAuthorization(AdminAuthPolicies.SuperAdmin);

        group.MapPost(string.Empty, CreatePlanAsync);
        group.MapGet(string.Empty, ListPlansAsync).AddEndpointFilter(TenantAdminEndpoints.VerifyAdminReadAsync);
        group.MapGet("/{planId}", GetPlanByIdAsync).AddEndpointFilter(TenantAdminEndpoints.VerifyAdminReadAsync);

        return endpoints;
    }

    private static async Task CreatePlanAsync(
        HttpContext httpContext,
        IIdentityAccountVerifier identityVerifier,
        CreatePlanHandler handler,
        GovernanceAuditService auditService,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var (authorized, actorSubjectId) = await TenantAdminEndpoints.TryAuthorizeMutationAsync(
            httpContext,
            identityVerifier,
            cancellationToken);
        if (!authorized)
        {
            return;
        }

        var (parseSuccess, requestModel, parseErrors) = await TenantAdminEndpoints.TryReadJsonRequestAsync<CreatePlanHttpRequest>(
            httpContext.Request,
            "The request body must be a valid JSON object matching CreatePlanRequest.",
            cancellationToken);
        if (!parseSuccess || requestModel is null)
        {
            await AdminProblemDetailsWriter.WriteValidationAsync(
                httpContext,
                "https://vital.internal/problems/invalid-request-body",
                "Invalid request body",
                "The request body must be a valid JSON object matching CreatePlanRequest.",
                "INVALID_REQUEST_BODY",
                parseErrors);
            return;
        }

        var logger = loggerFactory.CreateLogger("PlanAdminEndpoints");
        var traceId = AdminProblemDetailsWriter.ResolveTraceId(httpContext);

        CreatePlanResult result;
        try
        {
            result = await handler.HandleAsync(
                new CreatePlanCommand(requestModel.Code, requestModel.Name, requestModel.MaxActiveAccounts),
                cancellationToken);
        }
        catch (Exception ex) when (DatabaseExceptionClassifier.IsPostgreSqlUnavailable(ex))
        {
            logger.LogWarning(
                "PostgreSQL unavailable during administrative operation={OperationType} ActorSubjectId={ActorSubjectId} TraceId={TraceId}.",
                "CreatePlan",
                actorSubjectId,
                traceId);
            await AdminProblemDetailsWriter.WriteServiceUnavailableAsync(httpContext);
            return;
        }

        switch (result.Status)
        {
            case CreatePlanStatus.Created when result.Plan is not null:
                httpContext.Response.Headers.Location = $"/v1/plans/{result.Plan.Id:D}";
                logger.LogInformation(
                    "Administrative plan operation={OperationType} Outcome={Outcome} ActorSubjectId={ActorSubjectId} PlanId={PlanId} Code={Code} MaxActiveAccounts={MaxActiveAccounts} TraceId={TraceId} TimestampUtc={TimestampUtc}.",
                    "CreatePlan",
                    "Created",
                    actorSubjectId,
                    result.Plan.Id,
                    result.Plan.Code,
                    result.Plan.MaxActiveAccounts,
                    traceId,
                    result.Plan.CreatedAtUtc);

                await auditService.RecordAsync(
                    null,
                    null,
                    null,
                    "PLAN_CREATED",
                    actorSubjectId,
                    $"Plan comercial '{result.Plan.Name}' ({result.Plan.Code}) creado con capacidad de {result.Plan.MaxActiveAccounts} cuentas.",
                    cancellationToken);

                httpContext.Response.StatusCode = StatusCodes.Status201Created;
                await httpContext.Response.WriteAsJsonAsync(
                    ToHttpResponse(result.Plan),
                    AdminHttpJsonOptions.Default,
                    "application/json; charset=utf-8",
                    cancellationToken);
                return;

            case CreatePlanStatus.ValidationFailed when result.ValidationErrors is not null:
                await TenantAdminEndpoints.WriteValidationErrorsAsync(
                    httpContext,
                    "https://vital.internal/problems/validation-error",
                    "Validation failed",
                    "One or more validation errors occurred while creating the commercial plan.",
                    "VALIDATION_ERROR",
                    result.ValidationErrors);
                return;

            case CreatePlanStatus.CodeConflict:
            {
                var normalizedCode = Plan.NormalizeCode(requestModel.Code);
                logger.LogWarning(
                    "Administrative plan operation={OperationType} Outcome={Outcome} ActorSubjectId={ActorSubjectId} Code={Code} ExistingPlanId={ExistingPlanId} TraceId={TraceId}.",
                    "CreatePlan",
                    "CodeConflict",
                    actorSubjectId,
                    normalizedCode,
                    result.ExistingPlanId,
                    traceId);
                await AdminProblemDetailsWriter.WritePlanCodeConflictAsync(httpContext, normalizedCode);
                return;
            }

            default:
                await AdminProblemDetailsWriter.WriteInternalErrorAsync(httpContext);
                return;
        }
    }

    private static async Task ListPlansAsync(
        HttpContext httpContext,
        [FromServices] ListPlansHandler handler,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        ListPlansResult result;
        try
        {
            result = await handler.HandleAsync(cancellationToken);
        }
        catch (Exception ex) when (DatabaseExceptionClassifier.IsPostgreSqlUnavailable(ex))
        {
            loggerFactory.CreateLogger("PlanAdminEndpoints").LogWarning(
                "PostgreSQL unavailable while listing commercial plans (TraceId={TraceId}).",
                AdminProblemDetailsWriter.ResolveTraceId(httpContext));
            await AdminProblemDetailsWriter.WriteServiceUnavailableAsync(httpContext);
            return;
        }

        var responseBody = new PlanListHttpResponse(result.Items.Select(ToHttpResponse).ToArray());
        httpContext.Response.StatusCode = StatusCodes.Status200OK;
        await httpContext.Response.WriteAsJsonAsync(
            responseBody,
            AdminHttpJsonOptions.Default,
            "application/json; charset=utf-8",
            cancellationToken);
    }

    private static async Task GetPlanByIdAsync(
        string planId,
        HttpContext httpContext,
        [FromServices] GetPlanByIdHandler handler,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(planId, out var parsedPlanId) || parsedPlanId == Guid.Empty)
        {
            await AdminProblemDetailsWriter.WriteInvalidPlanIdAsync(httpContext);
            return;
        }

        PlanSummary? plan;
        try
        {
            plan = await handler.HandleAsync(new GetPlanByIdQuery(parsedPlanId), cancellationToken);
        }
        catch (Exception ex) when (DatabaseExceptionClassifier.IsPostgreSqlUnavailable(ex))
        {
            loggerFactory.CreateLogger("PlanAdminEndpoints").LogWarning(
                "PostgreSQL unavailable while querying commercial plan {PlanId} (TraceId={TraceId}).",
                parsedPlanId,
                AdminProblemDetailsWriter.ResolveTraceId(httpContext));
            await AdminProblemDetailsWriter.WriteServiceUnavailableAsync(httpContext);
            return;
        }

        if (plan is null)
        {
            await AdminProblemDetailsWriter.WritePlanNotFoundAsync(httpContext);
            return;
        }

        httpContext.Response.StatusCode = StatusCodes.Status200OK;
        await httpContext.Response.WriteAsJsonAsync(
            ToHttpResponse(plan),
            AdminHttpJsonOptions.Default,
            "application/json; charset=utf-8",
            cancellationToken);
    }

    private static PlanHttpResponse ToHttpResponse(PlanSummary plan) =>
        new(plan.Id, plan.Code, plan.Name, plan.MaxActiveAccounts, plan.CreatedAtUtc);
}
