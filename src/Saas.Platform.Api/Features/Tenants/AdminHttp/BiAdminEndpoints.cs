using Microsoft.AspNetCore.Mvc;
using Saas.Platform.Api.Features.Bi;

namespace Saas.Platform.Api.Features.Tenants.AdminHttp;

internal static class BiAdminEndpoints
{
    public static IEndpointRouteBuilder MapAdminBiEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/v1/bi/aggregates")
            .RequireAuthorization(AdminAuthPolicies.SuperAdmin);

        group.MapGet("/tenants-by-state", GetTenantsByStateAsync).AddEndpointFilter(TenantAdminEndpoints.VerifyAdminReadAsync);
        group.MapGet("/contracted-capacity", GetContractedCapacityAsync).AddEndpointFilter(TenantAdminEndpoints.VerifyAdminReadAsync);

        return endpoints;
    }

    private static async Task GetTenantsByStateAsync(
        HttpContext httpContext,
        [FromServices] GetTenantsByOperationalStateAggregateHandler handler,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        try
        {
            var envelope = await handler.HandleAsync(cancellationToken);
            httpContext.Response.StatusCode = StatusCodes.Status200OK;
            await httpContext.Response.WriteAsJsonAsync(
                envelope,
                AdminHttpJsonOptions.Default,
                "application/json; charset=utf-8",
                cancellationToken);
        }
        catch (Exception ex) when (DatabaseExceptionClassifier.IsPostgreSqlUnavailable(ex))
        {
            loggerFactory.CreateLogger("BiAdminEndpoints").LogWarning(
                "PostgreSQL unavailable while computing BI tenants-by-state aggregate (TraceId={TraceId}).",
                AdminProblemDetailsWriter.ResolveTraceId(httpContext));
            await AdminProblemDetailsWriter.WriteServiceUnavailableAsync(httpContext);
        }
    }

    private static async Task GetContractedCapacityAsync(
        HttpContext httpContext,
        [FromServices] GetContractedCapacityAggregateHandler handler,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        try
        {
            var envelope = await handler.HandleAsync(cancellationToken);
            httpContext.Response.StatusCode = StatusCodes.Status200OK;
            await httpContext.Response.WriteAsJsonAsync(
                envelope,
                AdminHttpJsonOptions.Default,
                "application/json; charset=utf-8",
                cancellationToken);
        }
        catch (Exception ex) when (DatabaseExceptionClassifier.IsPostgreSqlUnavailable(ex))
        {
            loggerFactory.CreateLogger("BiAdminEndpoints").LogWarning(
                "PostgreSQL unavailable while computing BI contracted-capacity aggregate (TraceId={TraceId}).",
                AdminProblemDetailsWriter.ResolveTraceId(httpContext));
            await AdminProblemDetailsWriter.WriteServiceUnavailableAsync(httpContext);
        }
    }
}
