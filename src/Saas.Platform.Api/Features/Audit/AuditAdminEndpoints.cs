using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Saas.Platform.Api.Features.Tenants.AdminHttp;

namespace Saas.Platform.Api.Features.Audit;

internal static class AuditAdminEndpoints
{
    private const int DefaultPage = 1;
    private const int DefaultPageSize = 20;
    private const int MaxPageSize = 50;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static IEndpointRouteBuilder MapAdminAuditEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/v1/audit")
            .RequireAuthorization(AdminAuthPolicies.SuperAdmin);

        group.MapGet(string.Empty, ListAuditEventsAsync).AddEndpointFilter(TenantAdminEndpoints.VerifyAdminReadAsync);

        return endpoints;
    }

    private static async Task ListAuditEventsAsync(
        HttpContext httpContext,
        [FromServices] GovernanceAuditService auditService,
        CancellationToken cancellationToken)
    {
        var query = httpContext.Request.Query;
        Guid? tenantId = null;
        if (query.TryGetValue("tenantId", out var tenantIdValues)
            && !string.IsNullOrWhiteSpace(tenantIdValues.ToString()))
        {
            if (!Guid.TryParse(tenantIdValues.ToString(), out var parsedTenantId))
            {
                await AdminProblemDetailsWriter.WriteValidationAsync(
                    httpContext,
                    "https://vital.internal/problems/invalid-tenant-id",
                    "Invalid tenantId filter",
                    "tenantId must be a valid UUID.",
                    "INVALID_TENANT_ID",
                    [new ValidationErrorItemResponse("tenantId", "uuid", "tenantId must be a valid UUID.")]);
                return;
            }
            tenantId = parsedTenantId;
        }

        var eventType = query.TryGetValue("eventType", out var eventTypeValues)
            ? eventTypeValues.ToString()
            : null;

        var page = DefaultPage;
        if (query.TryGetValue("page", out var pageValues)
            && (!int.TryParse(pageValues.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out page) || page < 1))
        {
            await AdminProblemDetailsWriter.WriteValidationAsync(
                httpContext,
                "https://vital.internal/problems/invalid-pagination",
                "Invalid pagination",
                "page must be >= 1.",
                "INVALID_PAGINATION",
                [new ValidationErrorItemResponse("page", "range", "page must be >= 1.")]);
            return;
        }

        var pageSize = DefaultPageSize;
        if (query.TryGetValue("pageSize", out var pageSizeValues)
            && (!int.TryParse(pageSizeValues.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out pageSize) || pageSize < 1 || pageSize > MaxPageSize))
        {
            await AdminProblemDetailsWriter.WriteValidationAsync(
                httpContext,
                "https://vital.internal/problems/invalid-pagination",
                "Invalid pagination",
                $"pageSize must be between 1 and {MaxPageSize}.",
                "INVALID_PAGINATION",
                [new ValidationErrorItemResponse("pageSize", "range", $"pageSize must be between 1 and {MaxPageSize}.")]);
            return;
        }

        try
        {
            var result = await auditService.ListAsync(tenantId, eventType, page, pageSize, cancellationToken);
            httpContext.Response.StatusCode = StatusCodes.Status200OK;
            httpContext.Response.ContentType = "application/json; charset=utf-8";
            await JsonSerializer.SerializeAsync(httpContext.Response.Body, result, JsonOptions, cancellationToken);
        }
        catch (Exception ex) when (DatabaseExceptionClassifier.IsPostgreSqlUnavailable(ex))
        {
            await AdminProblemDetailsWriter.WriteServiceUnavailableAsync(httpContext);
        }
    }
}
