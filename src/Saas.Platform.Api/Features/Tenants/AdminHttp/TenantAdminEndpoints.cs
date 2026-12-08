using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Mvc;
using Saas.Platform.Api.Domain;
using Saas.Platform.Api.Features.Audit;
using Saas.Platform.Api.Features.Tenants.DeletePendingTenant;
using Saas.Platform.Api.Features.Tenants.GetTenantById;
using Saas.Platform.Api.Features.Tenants.ListTenants;
using Saas.Platform.Api.Features.Tenants.ReactivateTenant;
using Saas.Platform.Api.Features.Tenants.RegisterTenant;
using Saas.Platform.Api.Features.Tenants.SuspendTenant;
using Saas.Platform.Api.Features.Tenants.UpdateTenantAdminData;
using Saas.Platform.Api.Features.Tenants.UpdateTenantBillingApplicability;
using Saas.Platform.Api.Features.Tenants.UpdateTenantQuota;

namespace Saas.Platform.Api.Features.Tenants.AdminHttp;

internal static class TenantAdminEndpoints
{
    internal const string TenantVersionResponseHeader = "X-Tenant-Version";
    internal const string ExpectedTenantVersionRequestHeader = "X-Expected-Tenant-Version";
    private const int MaxPatchBodyBytes = 16 * 1024;

    private static readonly JsonReaderOptions StrictPatchJsonOptions = new()
    {
        CommentHandling = JsonCommentHandling.Disallow,
        AllowTrailingCommas = false
    };

    public static IEndpointRouteBuilder MapAdminTenantEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/v1/tenants")
            .RequireAuthorization(AdminAuthPolicies.SuperAdmin);

        group.MapPost(string.Empty, RegisterTenantAsync);
        group.MapGet(string.Empty, ListTenantsAsync).AddEndpointFilter(VerifyAdminReadAsync);
        group.MapGet("/{tenantId}", GetTenantByIdAsync).AddEndpointFilter(VerifyAdminReadAsync);
        group.MapPatch("/{tenantId}", UpdateTenantAdminDataAsync);
        group.MapPut("/{tenantId}/quota", UpdateTenantQuotaAsync);
        group.MapPut("/{tenantId}/billing-applicability", UpdateTenantBillingApplicabilityAsync);
        group.MapPost("/{tenantId}/suspend", SuspendTenantAsync);
        group.MapPost("/{tenantId}/reactivate", ReactivateTenantAsync);
        group.MapDelete("/{tenantId}", DeletePendingTenantAsync);

        return endpoints;
    }

    private static async Task RegisterTenantAsync(
        HttpContext httpContext,
        IIdentityAccountVerifier identityVerifier,
        RegisterTenantHandler handler,
        GovernanceAuditService auditService,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        if (!AdminIdentityClaimsValidator.TryGetSubjectId(httpContext.User, out var actorSubjectId)
            || !TryExtractBearerToken(httpContext.Request, out var bearerToken))
        {
            await AdminProblemDetailsWriter.WriteUnauthorizedAsync(httpContext);
            return;
        }

        var (parseSuccess, requestModel, parseErrors) = await TryReadCreateRequestAsync(httpContext.Request, cancellationToken);
        if (!parseSuccess || requestModel is null)
        {
            await AdminProblemDetailsWriter.WriteValidationAsync(
                httpContext,
                "https://vital.internal/problems/invalid-request-body",
                "Invalid request body",
                "The request body must be a valid JSON object matching CreateTenantRequest.",
                "INVALID_REQUEST_BODY",
                parseErrors);
            return;
        }

        if (!await VerifySuperAdminOutcomeAsync(httpContext, identityVerifier, actorSubjectId, bearerToken, cancellationToken))
        {
            return;
        }

        var logger = loggerFactory.CreateLogger("TenantAdminEndpoints");
        var traceId = AdminProblemDetailsWriter.ResolveTraceId(httpContext);

        RegisterTenantResult result;
        try
        {
            result = await handler.HandleAsync(
                new RegisterTenantCommand(
                    requestModel.PublicId,
                    requestModel.Name,
                    requestModel.ContactEmail,
                    requestModel.InitialAdminFullName,
                    requestModel.InitialAdminEmail,
                    requestModel.MaxActiveAccounts),
                cancellationToken);
        }
        catch (Exception ex) when (DatabaseExceptionClassifier.IsPostgreSqlUnavailable(ex))
        {
            logger.LogWarning(
                "PostgreSQL unavailable during administrative tenant registration by actor {ActorSubjectId} (TraceId={TraceId}).",
                actorSubjectId,
                traceId);
            await AdminProblemDetailsWriter.WriteServiceUnavailableAsync(httpContext);
            return;
        }

        switch (result.Status)
        {
            case RegisterTenantStatus.Created when result.Tenant is not null:
                httpContext.Response.Headers.Location = $"/v1/tenants/{result.Tenant.Id:D}";
                logger.LogInformation(
                    "Administrative tenant operation={OperationType} Outcome={Outcome} ActorSubjectId={ActorSubjectId} TenantId={TenantId} PublicId={PublicId} OperationId={OperationId} TraceId={TraceId} TimestampUtc={TimestampUtc}.",
                    "RegisterTenant",
                    "Created",
                    actorSubjectId,
                    result.Tenant.Id,
                    result.Tenant.PublicId,
                    result.Tenant.InitialProvisioning?.OperationId,
                    traceId,
                    result.Tenant.CreatedAtUtc);

                await auditService.RecordAsync(
                    result.Tenant.Id,
                    result.Tenant.PublicId,
                    result.Tenant.Name,
                    "TENANT_REGISTERED",
                    actorSubjectId,
                    $"Clínica registrada ({result.Tenant.PublicId}) con cuota inicial de {result.Tenant.MaxActiveAccounts} cuentas.",
                    cancellationToken);

                await WriteDetailsResponseAsync(httpContext, StatusCodes.Status201Created, result.Tenant, cancellationToken);
                return;

            case RegisterTenantStatus.ValidationFailed:
                await WriteValidationErrorsAsync(
                    httpContext,
                    "https://vital.internal/problems/validation-error",
                    "Validation failed",
                    "One or more validation errors occurred while processing the tenant registration.",
                    "VALIDATION_ERROR",
                    result.ValidationErrors);
                return;

            case RegisterTenantStatus.Conflict when result.ConflictKind == RegisterTenantConflictKind.PublicIdAlreadyExists:
            {
                var normalizedSlug = Tenant.NormalizePublicId(requestModel.PublicId);
                logger.LogWarning(
                    "Administrative tenant operation={OperationType} Outcome={Outcome} ActorSubjectId={ActorSubjectId} PublicId={PublicId} ExistingTenantId={ExistingTenantId} TraceId={TraceId}.",
                    "RegisterTenant",
                    "PublicIdConflict",
                    actorSubjectId,
                    normalizedSlug,
                    result.ExistingTenantId,
                    traceId);

                await AdminProblemDetailsWriter.WriteConflictAsync(httpContext, normalizedSlug, result.ExistingTenantId);
                return;
            }

            default:
                logger.LogError(
                    "Unexpected internal conflict during administrative tenant registration by ActorSubjectId={ActorSubjectId} TraceId={TraceId}.",
                    actorSubjectId,
                    traceId);
                await AdminProblemDetailsWriter.WriteInternalErrorAsync(httpContext);
                return;
        }
    }

    private static async Task ListTenantsAsync(
        HttpContext httpContext,
        [FromServices] ListTenantsHandler handler,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        if (!TryParsePagination(httpContext.Request.Query, out var page, out var pageSize, out var paginationErrors))
        {
            await AdminProblemDetailsWriter.WriteValidationAsync(
                httpContext,
                "https://vital.internal/problems/invalid-pagination",
                "Invalid pagination parameters",
                $"Pagination parameters must satisfy page >= 1 and 1 <= pageSize <= {ListTenantsQuery.MaxPageSize}.",
                "INVALID_PAGINATION",
                paginationErrors);
            return;
        }

        ListTenantsResult result;
        try
        {
            result = await handler.HandleAsync(new ListTenantsQuery(page, pageSize), cancellationToken);
        }
        catch (Exception ex) when (DatabaseExceptionClassifier.IsPostgreSqlUnavailable(ex))
        {
            loggerFactory.CreateLogger("TenantAdminEndpoints").LogWarning(
                "PostgreSQL unavailable during administrative tenant listing (TraceId={TraceId}).",
                AdminProblemDetailsWriter.ResolveTraceId(httpContext));
            await AdminProblemDetailsWriter.WriteServiceUnavailableAsync(httpContext);
            return;
        }

        var responseBody = TenantAdminHttpMapper.ToListResponse(result);
        httpContext.Response.StatusCode = StatusCodes.Status200OK;
        await httpContext.Response.WriteAsJsonAsync(
            responseBody,
            AdminHttpJsonOptions.Default,
            "application/json; charset=utf-8",
            cancellationToken);
    }

    private static async Task GetTenantByIdAsync(
        string tenantId,
        HttpContext httpContext,
        GetTenantByIdHandler handler,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var parsedTenantId = await TryParseTenantRouteIdAsync(tenantId, httpContext);
        if (parsedTenantId is null)
        {
            return;
        }

        TenantDetails? details;
        try
        {
            details = await handler.HandleAsync(new GetTenantByIdQuery(parsedTenantId.Value), cancellationToken);
        }
        catch (Exception ex) when (DatabaseExceptionClassifier.IsPostgreSqlUnavailable(ex))
        {
            loggerFactory.CreateLogger("TenantAdminEndpoints").LogWarning(
                "PostgreSQL unavailable while querying tenant {TenantId} (TraceId={TraceId}).",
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

        await WriteDetailsResponseAsync(httpContext, StatusCodes.Status200OK, details, cancellationToken);
    }

    private static async Task UpdateTenantAdminDataAsync(
        string tenantId,
        HttpContext httpContext,
        IIdentityAccountVerifier identityVerifier,
        UpdateTenantAdminDataHandler handler,
        GovernanceAuditService auditService,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var parsedTenantId = await TryParseTenantRouteIdAsync(tenantId, httpContext);
        if (parsedTenantId is null)
        {
            return;
        }

        var (versionValid, expectedStamp) = await TryParseExpectedTenantVersionAsync(httpContext);
        if (!versionValid)
        {
            return;
        }

        var (authorized, actorSubjectId) = await TryAuthorizeMutationAsync(httpContext, identityVerifier, cancellationToken);
        if (!authorized)
        {
            return;
        }

        var (parseSuccess, hasName, name, hasContactEmail, contactEmail, parseErrors) =
            await TryReadPatchAdminRequestAsync(httpContext.Request, cancellationToken);
        if (!parseSuccess)
        {
            await AdminProblemDetailsWriter.WriteValidationAsync(
                httpContext,
                "https://vital.internal/problems/invalid-request-body",
                "Invalid request body",
                "The request body must be a JSON object with valid non-null name and/or contactEmail fields.",
                "INVALID_REQUEST_BODY",
                parseErrors);
            return;
        }

        var logger = loggerFactory.CreateLogger("TenantAdminEndpoints");
        var traceId = AdminProblemDetailsWriter.ResolveTraceId(httpContext);

        UpdateTenantAdminDataResult result;
        try
        {
            result = await handler.HandleAsync(
                new UpdateTenantAdminDataCommand(
                    parsedTenantId.Value,
                    hasName,
                    name,
                    hasContactEmail,
                    contactEmail,
                    expectedStamp),
                cancellationToken);
        }
        catch (Exception ex) when (DatabaseExceptionClassifier.IsPostgreSqlUnavailable(ex))
        {
            logger.LogWarning(
                "PostgreSQL unavailable during administrative operation={OperationType} ActorSubjectId={ActorSubjectId} TenantId={TenantId} TraceId={TraceId}.",
                "UpdateTenantAdminData",
                actorSubjectId,
                parsedTenantId.Value,
                traceId);
            await AdminProblemDetailsWriter.WriteServiceUnavailableAsync(httpContext);
            return;
        }

        switch (result.Status)
        {
            case UpdateTenantAdminDataStatus.Updated or UpdateTenantAdminDataStatus.NoChange when result.Tenant is not null:
                logger.LogInformation(
                    "Administrative tenant operation={OperationType} Outcome={Outcome} ActorSubjectId={ActorSubjectId} TenantId={TenantId} TraceId={TraceId} TimestampUtc={TimestampUtc}.",
                    "UpdateTenantAdminData",
                    result.Status.ToString(),
                    actorSubjectId,
                    parsedTenantId.Value,
                    traceId,
                    result.Tenant.UpdatedAtUtc);
                if (result.Status == UpdateTenantAdminDataStatus.Updated)
                {
                    await auditService.RecordAsync(
                        result.Tenant.Id,
                        result.Tenant.PublicId,
                        result.Tenant.Name,
                        "TENANT_UPDATED",
                        actorSubjectId,
                        $"Datos generales actualizados: {result.Tenant.Name}.",
                        cancellationToken);
                }
                await WriteDetailsResponseAsync(httpContext, StatusCodes.Status200OK, result.Tenant, cancellationToken);
                return;

            case UpdateTenantAdminDataStatus.ValidationFailed when result.ValidationErrors is not null:
                await WriteValidationErrorsAsync(
                    httpContext,
                    "https://vital.internal/problems/validation-error",
                    "Validation failed",
                    "One or more validation errors occurred while updating administrative tenant data.",
                    "VALIDATION_ERROR",
                    result.ValidationErrors);
                return;

            case UpdateTenantAdminDataStatus.NotFound:
                await AdminProblemDetailsWriter.WriteNotFoundAsync(httpContext);
                return;

            case UpdateTenantAdminDataStatus.ConcurrencyConflict:
                logger.LogWarning(
                    "Administrative tenant operation={OperationType} Outcome={Outcome} ActorSubjectId={ActorSubjectId} TenantId={TenantId} TraceId={TraceId}.",
                    "UpdateTenantAdminData",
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

    private static async Task UpdateTenantBillingApplicabilityAsync(
        string tenantId,
        HttpContext httpContext,
        IIdentityAccountVerifier identityVerifier,
        UpdateTenantBillingApplicabilityHandler handler,
        GovernanceAuditService auditService,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var parsedTenantId = await TryParseTenantRouteIdAsync(tenantId, httpContext);
        if (parsedTenantId is null)
        {
            return;
        }

        var (versionValid, expectedStamp) = await TryParseExpectedTenantVersionAsync(httpContext);
        if (!versionValid)
        {
            return;
        }

        var (authorized, actorSubjectId) = await TryAuthorizeMutationAsync(httpContext, identityVerifier, cancellationToken);
        if (!authorized)
        {
            return;
        }

        var (parseSuccess, requestModel, parseErrors) = await TryReadJsonRequestAsync<UpdateTenantBillingApplicabilityHttpRequest>(
            httpContext.Request,
            "The request body must be a valid JSON object matching UpdateTenantBillingApplicabilityRequest.",
            cancellationToken);
        if (!parseSuccess || requestModel is null)
        {
            await AdminProblemDetailsWriter.WriteValidationAsync(
                httpContext,
                "https://vital.internal/problems/invalid-request-body",
                "Invalid request body",
                "The request body must be a valid JSON object matching UpdateTenantBillingApplicabilityRequest.",
                "INVALID_REQUEST_BODY",
                parseErrors);
            return;
        }

        var logger = loggerFactory.CreateLogger("TenantAdminEndpoints");
        var traceId = AdminProblemDetailsWriter.ResolveTraceId(httpContext);

        UpdateTenantBillingApplicabilityResult result;
        try
        {
            result = await handler.HandleAsync(
                new UpdateTenantBillingApplicabilityCommand(parsedTenantId.Value, requestModel.UsesBilling, expectedStamp),
                cancellationToken);
        }
        catch (Exception ex) when (DatabaseExceptionClassifier.IsPostgreSqlUnavailable(ex))
        {
            logger.LogWarning(
                "PostgreSQL unavailable during administrative operation={OperationType} ActorSubjectId={ActorSubjectId} TenantId={TenantId} TraceId={TraceId}.",
                "UpdateTenantBillingApplicability",
                actorSubjectId,
                parsedTenantId.Value,
                traceId);
            await AdminProblemDetailsWriter.WriteServiceUnavailableAsync(httpContext);
            return;
        }

        switch (result.Status)
        {
            case UpdateTenantBillingApplicabilityStatus.Updated or UpdateTenantBillingApplicabilityStatus.NoChange when result.Tenant is not null:
                logger.LogInformation(
                    "Administrative tenant operation={OperationType} Outcome={Outcome} ActorSubjectId={ActorSubjectId} TenantId={TenantId} UsesBilling={UsesBilling} TraceId={TraceId} TimestampUtc={TimestampUtc}.",
                    "UpdateTenantBillingApplicability",
                    result.Status.ToString(),
                    actorSubjectId,
                    parsedTenantId.Value,
                    result.Tenant.UsesBilling,
                    traceId,
                    result.Tenant.UpdatedAtUtc);
                if (result.Status == UpdateTenantBillingApplicabilityStatus.Updated)
                {
                    await auditService.RecordAsync(
                        result.Tenant.Id,
                        result.Tenant.PublicId,
                        result.Tenant.Name,
                        "TENANT_BILLING_UPDATED",
                        actorSubjectId,
                        $"Módulo de cobranza {(result.Tenant.UsesBilling == true ? "habilitado" : "deshabilitado")}.",
                        cancellationToken);
                }
                await WriteDetailsResponseAsync(httpContext, StatusCodes.Status200OK, result.Tenant, cancellationToken);
                return;

            case UpdateTenantBillingApplicabilityStatus.ValidationFailed when result.ValidationErrors is not null:
                await WriteValidationErrorsAsync(
                    httpContext,
                    "https://vital.internal/problems/validation-error",
                    "Validation failed",
                    "One or more validation errors occurred while updating tenant billing applicability.",
                    "VALIDATION_ERROR",
                    result.ValidationErrors);
                return;

            case UpdateTenantBillingApplicabilityStatus.NotFound:
                await AdminProblemDetailsWriter.WriteNotFoundAsync(httpContext);
                return;

            case UpdateTenantBillingApplicabilityStatus.ConcurrencyConflict:
                logger.LogWarning(
                    "Administrative tenant operation={OperationType} Outcome={Outcome} ActorSubjectId={ActorSubjectId} TenantId={TenantId} TraceId={TraceId}.",
                    "UpdateTenantBillingApplicability",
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

    private static async Task UpdateTenantQuotaAsync(
        string tenantId,
        HttpContext httpContext,
        IIdentityAccountVerifier identityVerifier,
        UpdateTenantQuotaHandler handler,
        GovernanceAuditService auditService,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var parsedTenantId = await TryParseTenantRouteIdAsync(tenantId, httpContext);
        if (parsedTenantId is null)
        {
            return;
        }

        var (versionValid, expectedStamp) = await TryParseExpectedTenantVersionAsync(httpContext);
        if (!versionValid)
        {
            return;
        }

        var (authorized, actorSubjectId) = await TryAuthorizeMutationAsync(httpContext, identityVerifier, cancellationToken);
        if (!authorized)
        {
            return;
        }

        var (parseSuccess, requestModel, parseErrors) = await TryReadJsonRequestAsync<UpdateTenantQuotaHttpRequest>(
            httpContext.Request,
            "The request body must be a valid JSON object matching UpdateTenantQuotaRequest.",
            cancellationToken);
        if (!parseSuccess || requestModel is null)
        {
            await AdminProblemDetailsWriter.WriteValidationAsync(
                httpContext,
                "https://vital.internal/problems/invalid-request-body",
                "Invalid request body",
                "The request body must be a valid JSON object matching UpdateTenantQuotaRequest.",
                "INVALID_REQUEST_BODY",
                parseErrors);
            return;
        }

        var logger = loggerFactory.CreateLogger("TenantAdminEndpoints");
        var traceId = AdminProblemDetailsWriter.ResolveTraceId(httpContext);

        UpdateTenantQuotaResult result;
        try
        {
            result = await handler.HandleAsync(
                new UpdateTenantQuotaCommand(parsedTenantId.Value, requestModel.MaxActiveAccounts, expectedStamp),
                cancellationToken);
        }
        catch (Exception ex) when (DatabaseExceptionClassifier.IsPostgreSqlUnavailable(ex))
        {
            logger.LogWarning(
                "PostgreSQL unavailable during administrative operation={OperationType} ActorSubjectId={ActorSubjectId} TenantId={TenantId} TraceId={TraceId}.",
                "UpdateTenantQuota",
                actorSubjectId,
                parsedTenantId.Value,
                traceId);
            await AdminProblemDetailsWriter.WriteServiceUnavailableAsync(httpContext);
            return;
        }

        switch (result.Status)
        {
            case UpdateTenantQuotaStatus.Updated or UpdateTenantQuotaStatus.NoChange when result.Tenant is not null:
                logger.LogInformation(
                    "Administrative tenant operation={OperationType} Outcome={Outcome} ActorSubjectId={ActorSubjectId} TenantId={TenantId} MaxActiveAccounts={MaxActiveAccounts} TraceId={TraceId} TimestampUtc={TimestampUtc}.",
                    "UpdateTenantQuota",
                    result.Status.ToString(),
                    actorSubjectId,
                    parsedTenantId.Value,
                    result.Tenant.MaxActiveAccounts,
                    traceId,
                    result.Tenant.UpdatedAtUtc);
                if (result.Status == UpdateTenantQuotaStatus.Updated)
                {
                    await auditService.RecordAsync(
                        result.Tenant.Id,
                        result.Tenant.PublicId,
                        result.Tenant.Name,
                        "TENANT_QUOTA_UPDATED",
                        actorSubjectId,
                        $"Cuota de cuentas activas actualizada a {result.Tenant.MaxActiveAccounts}.",
                        cancellationToken);
                }
                await WriteDetailsResponseAsync(httpContext, StatusCodes.Status200OK, result.Tenant, cancellationToken);
                return;

            case UpdateTenantQuotaStatus.ValidationFailed when result.ValidationErrors is not null:
                await WriteValidationErrorsAsync(
                    httpContext,
                    "https://vital.internal/problems/validation-error",
                    "Validation failed",
                    "One or more validation errors occurred while updating tenant quota.",
                    "VALIDATION_ERROR",
                    result.ValidationErrors);
                return;

            case UpdateTenantQuotaStatus.ReductionNotSupported:
                logger.LogWarning(
                    "Administrative tenant operation={OperationType} Outcome={Outcome} ActorSubjectId={ActorSubjectId} TenantId={TenantId} TraceId={TraceId}.",
                    "UpdateTenantQuota",
                    "ReductionNotSupported",
                    actorSubjectId,
                    parsedTenantId.Value,
                    traceId);
                await AdminProblemDetailsWriter.WriteQuotaReductionNotSupportedAsync(httpContext);
                return;

            case UpdateTenantQuotaStatus.ExceedsPlanLimit:
                logger.LogWarning(
                    "Administrative tenant operation={OperationType} Outcome={Outcome} ActorSubjectId={ActorSubjectId} TenantId={TenantId} TraceId={TraceId}.",
                    "UpdateTenantQuota",
                    "ExceedsPlanLimit",
                    actorSubjectId,
                    parsedTenantId.Value,
                    traceId);
                await AdminProblemDetailsWriter.WriteQuotaExceedsPlanLimitAsync(
                    httpContext,
                    result.ValidationErrors is { Count: > 0 }
                        ? result.ValidationErrors[0].Message
                        : "Requested MaxActiveAccounts exceeds the assigned plan limit.");
                return;

            case UpdateTenantQuotaStatus.NotFound:
                await AdminProblemDetailsWriter.WriteNotFoundAsync(httpContext);
                return;

            case UpdateTenantQuotaStatus.ConcurrencyConflict:
                logger.LogWarning(
                    "Administrative tenant operation={OperationType} Outcome={Outcome} ActorSubjectId={ActorSubjectId} TenantId={TenantId} TraceId={TraceId}.",
                    "UpdateTenantQuota",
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

    private static async Task SuspendTenantAsync(
        string tenantId,
        HttpContext httpContext,
        IIdentityAccountVerifier identityVerifier,
        SuspendTenantHandler handler,
        GovernanceAuditService auditService,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var parsedTenantId = await TryParseTenantRouteIdAsync(tenantId, httpContext);
        if (parsedTenantId is null)
        {
            return;
        }

        var (versionValid, expectedStamp) = await TryParseExpectedTenantVersionAsync(httpContext);
        if (!versionValid)
        {
            return;
        }

        var (authorized, actorSubjectId) = await TryAuthorizeMutationAsync(httpContext, identityVerifier, cancellationToken);
        if (!authorized)
        {
            return;
        }

        var logger = loggerFactory.CreateLogger("TenantAdminEndpoints");
        var traceId = AdminProblemDetailsWriter.ResolveTraceId(httpContext);

        var (parsed, body, errors) = await TryReadJsonRequestAsync<SuspendTenantHttpRequest>(
            httpContext.Request, "Provide a suspension reason in a JSON object.", cancellationToken);
        var reason = body?.Reason?.Trim();
        if (!parsed || string.IsNullOrEmpty(reason) || reason.Length > 500)
        {
            await AdminProblemDetailsWriter.WriteValidationAsync(
                httpContext,
                "https://vital.internal/problems/invalid-suspension-reason",
                "Invalid suspension reason",
                "The suspension reason must contain between 1 and 500 characters.",
                "INVALID_SUSPENSION_REASON",
                errors);
            return;
        }

        SuspendTenantResult result;
        try
        {
            result = await handler.HandleAsync(
                new SuspendTenantCommand(parsedTenantId.Value, expectedStamp),
                cancellationToken);
        }
        catch (Exception ex) when (DatabaseExceptionClassifier.IsPostgreSqlUnavailable(ex))
        {
            logger.LogWarning(
                "PostgreSQL unavailable during administrative operation={OperationType} ActorSubjectId={ActorSubjectId} TenantId={TenantId} TraceId={TraceId}.",
                "SuspendTenant",
                actorSubjectId,
                parsedTenantId.Value,
                traceId);
            await AdminProblemDetailsWriter.WriteServiceUnavailableAsync(httpContext);
            return;
        }

        switch (result.Status)
        {
            case SuspendTenantStatus.Suspended or SuspendTenantStatus.AlreadySuspended when result.Tenant is not null:
                if (result.Status == SuspendTenantStatus.Suspended)
                {
                    logger.LogInformation(
                        "Administrative tenant operation={OperationType} Outcome={Outcome} ActorSubjectId={ActorSubjectId} TenantId={TenantId} OperationalState={OperationalState} TraceId={TraceId} TimestampUtc={TimestampUtc} SuspensionReason={SuspensionReason}.",
                        "SuspendTenant", result.Status.ToString(), actorSubjectId, parsedTenantId.Value,
                        result.Tenant.OperationalStateCode, traceId, result.Tenant.UpdatedAtUtc, reason);
                    await auditService.RecordAsync(
                        result.Tenant.Id,
                        result.Tenant.PublicId,
                        result.Tenant.Name,
                        "TENANT_SUSPENDED",
                        actorSubjectId,
                        $"Clínica suspendida. Motivo: {reason}",
                        cancellationToken);
                }
                await WriteDetailsResponseAsync(httpContext, StatusCodes.Status200OK, result.Tenant, cancellationToken);
                return;

            case SuspendTenantStatus.NotFound:
                await AdminProblemDetailsWriter.WriteNotFoundAsync(httpContext);
                return;

            case SuspendTenantStatus.InvalidStateTransition:
                logger.LogWarning(
                    "Administrative tenant operation={OperationType} Outcome={Outcome} ActorSubjectId={ActorSubjectId} TenantId={TenantId} TraceId={TraceId}.",
                    "SuspendTenant",
                    "InvalidStateTransition",
                    actorSubjectId,
                    parsedTenantId.Value,
                    traceId);
                await AdminProblemDetailsWriter.WriteStateConflictAsync(
                    httpContext,
                    "https://vital.internal/problems/invalid-tenant-state-transition",
                    "Invalid tenant state transition",
                    result.Reason ?? "Tenant state cannot transition to SUSPENDIDA.",
                    "INVALID_TENANT_STATE_TRANSITION");
                return;

            case SuspendTenantStatus.ConcurrencyConflict:
                logger.LogWarning(
                    "Administrative tenant operation={OperationType} Outcome={Outcome} ActorSubjectId={ActorSubjectId} TenantId={TenantId} TraceId={TraceId}.",
                    "SuspendTenant",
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

    private static async Task DeletePendingTenantAsync(
        string tenantId,
        HttpContext httpContext,
        IIdentityAccountVerifier identityVerifier,
        DeletePendingTenantHandler handler,
        GovernanceAuditService auditService,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var parsedTenantId = await TryParseTenantRouteIdAsync(tenantId, httpContext);
        if (parsedTenantId is null)
        {
            return;
        }

        var (versionValid, expectedStamp) = await TryParseExpectedTenantVersionAsync(httpContext);
        if (!versionValid)
        {
            return;
        }

        var (authorized, actorSubjectId) = await TryAuthorizeMutationAsync(httpContext, identityVerifier, cancellationToken);
        if (!authorized)
        {
            return;
        }

        var logger = loggerFactory.CreateLogger("TenantAdminEndpoints");
        var traceId = AdminProblemDetailsWriter.ResolveTraceId(httpContext);

        DeletePendingTenantResult result;
        try
        {
            result = await handler.HandleAsync(
                new DeletePendingTenantCommand(parsedTenantId.Value, expectedStamp),
                cancellationToken);
        }
        catch (Exception ex) when (DatabaseExceptionClassifier.IsPostgreSqlUnavailable(ex))
        {
            logger.LogWarning(
                "PostgreSQL unavailable during administrative operation={OperationType} ActorSubjectId={ActorSubjectId} TenantId={TenantId} TraceId={TraceId}.",
                "DeletePendingTenant",
                actorSubjectId,
                parsedTenantId.Value,
                traceId);
            await AdminProblemDetailsWriter.WriteServiceUnavailableAsync(httpContext);
            return;
        }

        switch (result.Status)
        {
            case DeletePendingTenantStatus.Deleted:
                logger.LogInformation(
                    "Administrative tenant operation={OperationType} Outcome={Outcome} ActorSubjectId={ActorSubjectId} TenantId={TenantId} TraceId={TraceId}.",
                    "DeletePendingTenant", "Deleted", actorSubjectId, parsedTenantId.Value, traceId);
                await auditService.RecordAsync(
                    parsedTenantId.Value,
                    null,
                    null,
                    "TENANT_PENDING_DELETED",
                    actorSubjectId,
                    $"Clínica pendiente ({parsedTenantId.Value:D}) eliminada antes de su activación.",
                    cancellationToken);
                httpContext.Response.StatusCode = StatusCodes.Status204NoContent;
                return;

            case DeletePendingTenantStatus.NotFound:
                await AdminProblemDetailsWriter.WriteNotFoundAsync(httpContext);
                return;

            case DeletePendingTenantStatus.InvalidState:
                logger.LogWarning(
                    "Administrative tenant operation={OperationType} Outcome={Outcome} ErrorCode={ErrorCode} ActorSubjectId={ActorSubjectId} TenantId={TenantId} TraceId={TraceId}.",
                    "DeletePendingTenant",
                    "InvalidState",
                    result.ErrorCode,
                    actorSubjectId,
                    parsedTenantId.Value,
                    traceId);
                await AdminProblemDetailsWriter.WriteStateConflictAsync(
                    httpContext,
                    "https://vital.internal/problems/invalid-tenant-state-transition",
                    "Tenant cannot be deleted",
                    result.Reason ?? "Only PENDIENTE_ADMIN clinics without provisioning evidence can be deleted.",
                    result.ErrorCode ?? "TENANT_NOT_PENDING_ADMIN");
                return;

            case DeletePendingTenantStatus.ConcurrencyConflict:
                await AdminProblemDetailsWriter.WriteConcurrencyConflictAsync(httpContext);
                return;

            default:
                await AdminProblemDetailsWriter.WriteInternalErrorAsync(httpContext);
                return;
        }
    }

    private static async Task ReactivateTenantAsync(
        string tenantId,
        HttpContext httpContext,
        IIdentityAccountVerifier identityVerifier,
        ReactivateTenantHandler handler,
        GovernanceAuditService auditService,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var parsedTenantId = await TryParseTenantRouteIdAsync(tenantId, httpContext);
        if (parsedTenantId is null)
        {
            return;
        }

        var (versionValid, expectedStamp) = await TryParseExpectedTenantVersionAsync(httpContext);
        if (!versionValid)
        {
            return;
        }

        var (authorized, actorSubjectId) = await TryAuthorizeMutationAsync(httpContext, identityVerifier, cancellationToken);
        if (!authorized)
        {
            return;
        }

        var logger = loggerFactory.CreateLogger("TenantAdminEndpoints");
        var traceId = AdminProblemDetailsWriter.ResolveTraceId(httpContext);

        ReactivateTenantResult result;
        try
        {
            result = await handler.HandleAsync(
                new ReactivateTenantCommand(parsedTenantId.Value, expectedStamp),
                cancellationToken);
        }
        catch (Exception ex) when (DatabaseExceptionClassifier.IsPostgreSqlUnavailable(ex))
        {
            logger.LogWarning(
                "PostgreSQL unavailable during administrative operation={OperationType} ActorSubjectId={ActorSubjectId} TenantId={TenantId} TraceId={TraceId}.",
                "ReactivateTenant",
                actorSubjectId,
                parsedTenantId.Value,
                traceId);
            await AdminProblemDetailsWriter.WriteServiceUnavailableAsync(httpContext);
            return;
        }

        switch (result.Status)
        {
            case ReactivateTenantStatus.Reactivated or ReactivateTenantStatus.AlreadyActive when result.Tenant is not null:
                logger.LogInformation(
                    "Administrative tenant operation={OperationType} Outcome={Outcome} ActorSubjectId={ActorSubjectId} TenantId={TenantId} OperationalState={OperationalState} TraceId={TraceId} TimestampUtc={TimestampUtc}.",
                    "ReactivateTenant",
                    result.Status.ToString(),
                    actorSubjectId,
                    parsedTenantId.Value,
                    result.Tenant.OperationalStateCode,
                    traceId,
                    result.Tenant.UpdatedAtUtc);
                if (result.Status == ReactivateTenantStatus.Reactivated)
                {
                    await auditService.RecordAsync(
                        result.Tenant.Id,
                        result.Tenant.PublicId,
                        result.Tenant.Name,
                        "TENANT_REACTIVATED",
                        actorSubjectId,
                        "Acceso operativo de la clínica reactivado.",
                        cancellationToken);
                }
                await WriteDetailsResponseAsync(httpContext, StatusCodes.Status200OK, result.Tenant, cancellationToken);
                return;

            case ReactivateTenantStatus.NotFound:
                await AdminProblemDetailsWriter.WriteNotFoundAsync(httpContext);
                return;

            case ReactivateTenantStatus.InvalidStateTransition:
                logger.LogWarning(
                    "Administrative tenant operation={OperationType} Outcome={Outcome} ActorSubjectId={ActorSubjectId} TenantId={TenantId} TraceId={TraceId}.",
                    "ReactivateTenant",
                    "InvalidStateTransition",
                    actorSubjectId,
                    parsedTenantId.Value,
                    traceId);
                await AdminProblemDetailsWriter.WriteStateConflictAsync(
                    httpContext,
                    "https://vital.internal/problems/invalid-tenant-state-transition",
                    "Invalid tenant state transition",
                    result.Reason ?? "Tenant state cannot transition to ACTIVA through administrative reactivation.",
                    "INVALID_TENANT_STATE_TRANSITION");
                return;

            case ReactivateTenantStatus.PrerequisiteUnmet:
                logger.LogWarning(
                    "Administrative tenant operation={OperationType} Outcome={Outcome} ActorSubjectId={ActorSubjectId} TenantId={TenantId} TraceId={TraceId}.",
                    "ReactivateTenant",
                    "PrerequisiteUnmet",
                    actorSubjectId,
                    parsedTenantId.Value,
                    traceId);
                await AdminProblemDetailsWriter.WriteStateConflictAsync(
                    httpContext,
                    "https://vital.internal/problems/tenant-reactivation-prerequisite-unmet",
                    "Reactivation prerequisite unmet",
                    result.Reason ?? "Tenant does not satisfy reactivation prerequisites.",
                    "TENANT_REACTIVATION_PREREQUISITE_UNMET");
                return;

            case ReactivateTenantStatus.ConcurrencyConflict:
                logger.LogWarning(
                    "Administrative tenant operation={OperationType} Outcome={Outcome} ActorSubjectId={ActorSubjectId} TenantId={TenantId} TraceId={TraceId}.",
                    "ReactivateTenant",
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

    internal static async Task<Guid?> TryParseTenantRouteIdAsync(string tenantId, HttpContext httpContext)
    {
        if (!Guid.TryParse(tenantId, out var parsedTenantId) || parsedTenantId == Guid.Empty)
        {
            await AdminProblemDetailsWriter.WriteInvalidTenantIdAsync(httpContext);
            return null;
        }

        return parsedTenantId;
    }

    internal static async Task<(bool Valid, Guid ExpectedStamp)> TryParseExpectedTenantVersionAsync(HttpContext httpContext)
    {
        if (!httpContext.Request.Headers.TryGetValue(ExpectedTenantVersionRequestHeader, out var values))
        {
            await AdminProblemDetailsWriter.WriteMissingTenantVersionAsync(httpContext);
            return (false, Guid.Empty);
        }

        if (values.Count != 1)
        {
            await AdminProblemDetailsWriter.WriteInvalidTenantVersionAsync(httpContext);
            return (false, Guid.Empty);
        }

        var raw = values[0]?.Trim();
        if (string.IsNullOrEmpty(raw))
        {
            await AdminProblemDetailsWriter.WriteMissingTenantVersionAsync(httpContext);
            return (false, Guid.Empty);
        }

        if (!Guid.TryParseExact(raw, "D", out var parsedStamp) || parsedStamp == Guid.Empty)
        {
            await AdminProblemDetailsWriter.WriteInvalidTenantVersionAsync(httpContext);
            return (false, Guid.Empty);
        }

        return (true, parsedStamp);
    }

    internal static async Task<(bool Authorized, Guid ActorSubjectId)> TryAuthorizeMutationAsync(
        HttpContext httpContext,
        IIdentityAccountVerifier identityVerifier,
        CancellationToken cancellationToken)
    {
        if (!AdminIdentityClaimsValidator.TryGetSubjectId(httpContext.User, out var actorSubjectId)
            || !TryExtractBearerToken(httpContext.Request, out var bearerToken))
        {
            await AdminProblemDetailsWriter.WriteUnauthorizedAsync(httpContext);
            return (false, Guid.Empty);
        }

        var verified = await VerifySuperAdminOutcomeAsync(httpContext, identityVerifier, actorSubjectId, bearerToken, cancellationToken);
        return (verified, verified ? actorSubjectId : Guid.Empty);
    }

    internal static async ValueTask<object?> VerifyAdminReadAsync(
        EndpointFilterInvocationContext context,
        EndpointFilterDelegate next)
    {
        var httpContext = context.HttpContext;
        if (!AdminIdentityClaimsValidator.TryGetSubjectId(httpContext.User, out var subjectId)
            || !TryExtractBearerToken(httpContext.Request, out var bearerToken))
        {
            await AdminProblemDetailsWriter.WriteUnauthorizedAsync(httpContext);
            return Results.Empty;
        }

        var verifier = httpContext.RequestServices.GetRequiredService<IIdentityAccountVerifier>();
        if (!await VerifySuperAdminOutcomeAsync(httpContext, verifier, subjectId, bearerToken, httpContext.RequestAborted))
        {
            return Results.Empty;
        }

        return await next(context);
    }

    private static async Task<bool> VerifySuperAdminOutcomeAsync(
        HttpContext httpContext,
        IIdentityAccountVerifier identityVerifier,
        Guid actorSubjectId,
        string bearerToken,
        CancellationToken cancellationToken)
    {
        var verificationOutcome = await identityVerifier.VerifySuperAdminAsync(
            actorSubjectId,
            bearerToken,
            cancellationToken);

        switch (verificationOutcome)
        {
            case IdentityAccountVerificationOutcome.Verified:
                return true;
            case IdentityAccountVerificationOutcome.Unauthorized:
                await AdminProblemDetailsWriter.WriteUnauthorizedAsync(httpContext);
                return false;
            case IdentityAccountVerificationOutcome.Forbidden:
                await AdminProblemDetailsWriter.WriteForbiddenAsync(httpContext);
                return false;
            default:
                await AdminProblemDetailsWriter.WriteServiceUnavailableAsync(httpContext);
                return false;
        }
    }

    private static async Task WriteDetailsResponseAsync(
        HttpContext httpContext,
        int statusCode,
        TenantDetails details,
        CancellationToken cancellationToken)
    {
        var responseBody = TenantAdminHttpMapper.ToDetailsResponse(details);
        httpContext.Response.StatusCode = statusCode;
        if (details.ConcurrencyStamp != Guid.Empty)
        {
            httpContext.Response.Headers[TenantVersionResponseHeader] = details.ConcurrencyStamp.ToString("D");
        }

        await httpContext.Response.WriteAsJsonAsync(
            responseBody,
            AdminHttpJsonOptions.Default,
            "application/json; charset=utf-8",
            cancellationToken);
    }

    internal static Task WriteValidationErrorsAsync(
        HttpContext httpContext,
        string type,
        string title,
        string detail,
        string code,
        IReadOnlyList<TenantValidationError> domainErrors)
    {
        var errors = domainErrors
            .Select(err => new ValidationErrorItemResponse(
                TenantAdminHttpMapper.ToCamelCaseField(err.Field),
                err.Code,
                err.Message))
            .ToArray();

        return AdminProblemDetailsWriter.WriteValidationAsync(
            httpContext,
            type,
            title,
            detail,
            code,
            errors);
    }

    private static bool TryExtractBearerToken(HttpRequest request, out string token)
    {
        token = string.Empty;
        if (!request.Headers.TryGetValue("Authorization", out var headerValues) || headerValues.Count != 1)
        {
            return false;
        }

        var rawHeader = headerValues[0];
        if (string.IsNullOrWhiteSpace(rawHeader)
            || !rawHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        token = rawHeader["Bearer ".Length..].Trim();
        return !string.IsNullOrWhiteSpace(token);
    }

    private static Task<(bool Success, CreateTenantHttpRequest? Request, IReadOnlyList<ValidationErrorItemResponse> Errors)>
        TryReadCreateRequestAsync(HttpRequest request, CancellationToken cancellationToken) =>
        TryReadJsonRequestAsync<CreateTenantHttpRequest>(
            request,
            "The request body must be a valid JSON object matching CreateTenantRequest.",
            cancellationToken);

    internal static async Task<(bool Success, TRequest? Request, IReadOnlyList<ValidationErrorItemResponse> Errors)>
        TryReadJsonRequestAsync<TRequest>(
            HttpRequest request,
            string malformedHint,
            CancellationToken cancellationToken)
        where TRequest : class
    {
        if (request.ContentType is null
            || !request.ContentType.Contains("application/json", StringComparison.OrdinalIgnoreCase))
        {
            return (
                false,
                null,
                [new ValidationErrorItemResponse("body", "content_type", "Content-Type must be application/json.")]);
        }

        try
        {
            var parsed = await JsonSerializer.DeserializeAsync<TRequest>(
                request.Body,
                AdminHttpJsonOptions.Default,
                cancellationToken);

            if (parsed is null)
            {
                return (
                    false,
                    null,
                    [new ValidationErrorItemResponse("body", "required", malformedHint)]);
            }

            return (true, parsed, []);
        }
        catch (JsonException)
        {
            return (
                false,
                null,
                [new ValidationErrorItemResponse("body", "format", "Request body contains malformed JSON, unknown fields, or incompatible value types.")]);
        }
    }

    private static async Task<(bool Success, bool HasName, string? Name, bool HasContactEmail, string? ContactEmail, IReadOnlyList<ValidationErrorItemResponse> Errors)>
        TryReadPatchAdminRequestAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        if (request.ContentType is null
            || !request.ContentType.Contains("application/json", StringComparison.OrdinalIgnoreCase))
        {
            return (false, false, null, false, null, [new ValidationErrorItemResponse("body", "content_type", "Content-Type must be application/json.")]);
        }

        if (request.ContentLength is > MaxPatchBodyBytes)
        {
            return (false, false, null, false, null, [new ValidationErrorItemResponse("body", "length", "Request body exceeds maximum allowed size.")]);
        }

        using var ms = new MemoryStream();
        var buffer = new byte[4096];
        var total = 0;
        int read;
        while ((read = await request.Body.ReadAsync(buffer, cancellationToken)) > 0)
        {
            total += read;
            if (total > MaxPatchBodyBytes)
            {
                return (false, false, null, false, null, [new ValidationErrorItemResponse("body", "length", "Request body exceeds maximum allowed size.")]);
            }

            ms.Write(buffer, 0, read);
        }

        if (total == 0)
        {
            return (false, false, null, false, null, [new ValidationErrorItemResponse("body", "required", "Request body cannot be empty.")]);
        }

        try
        {
            var reader = new Utf8JsonReader(ms.GetBuffer().AsSpan(0, total), StrictPatchJsonOptions);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return (false, false, null, false, null, [new ValidationErrorItemResponse("body", "format", "Request body must be a JSON object.")]);
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            bool hasName = false, hasContactEmail = false;
            string? name = null, contactEmail = null;

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                {
                    if (reader.Read())
                    {
                        return (false, false, null, false, null, [new ValidationErrorItemResponse("body", "format", "Request body contains trailing JSON tokens.")]);
                    }

                    return (hasName || hasContactEmail)
                        ? (true, hasName, name, hasContactEmail, contactEmail, [])
                        : (false, false, null, false, null, [new ValidationErrorItemResponse("body", "required", "At least one administrative field (name or contactEmail) must be provided.")]);
                }

                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    return (false, false, null, false, null, [new ValidationErrorItemResponse("body", "format", "Invalid JSON object structure.")]);
                }

                var propertyName = reader.GetString() ?? string.Empty;
                if (!seen.Add(propertyName))
                {
                    return (false, false, null, false, null, [new ValidationErrorItemResponse(propertyName, "duplicate", "Duplicate JSON property is not allowed.")]);
                }

                if (!reader.Read())
                {
                    return (false, false, null, false, null, [new ValidationErrorItemResponse("body", "format", "JSON property value is missing.")]);
                }

                switch (propertyName)
                {
                    case "name":
                        if (reader.TokenType != JsonTokenType.String)
                        {
                            return (false, false, null, false, null, [new ValidationErrorItemResponse("name", "type", "name must be a non-null string when provided; omit the field to keep unchanged.")]);
                        }

                        hasName = true;
                        name = reader.GetString();
                        break;

                    case "contactEmail":
                        if (reader.TokenType != JsonTokenType.String)
                        {
                            return (false, false, null, false, null, [new ValidationErrorItemResponse("contactEmail", "type", "contactEmail must be a non-null string when provided; omit the field to keep unchanged.")]);
                        }

                        hasContactEmail = true;
                        contactEmail = reader.GetString();
                        break;

                    default:
                        return (false, false, null, false, null, [new ValidationErrorItemResponse("body", "unknown_field", $"Field '{propertyName}' is not permitted on PATCH /v1/tenants/{{tenantId}}.")]);
                }
            }

            return (false, false, null, false, null, [new ValidationErrorItemResponse("body", "format", "Incomplete JSON object.")]);
        }
        catch (JsonException)
        {
            return (false, false, null, false, null, [new ValidationErrorItemResponse("body", "format", "Request body contains malformed JSON.")]);
        }
    }

    private static bool TryParsePagination(
        IQueryCollection query,
        out int page,
        out int pageSize,
        out IReadOnlyList<ValidationErrorItemResponse> errors)
    {
        page = ListTenantsQuery.DefaultPage;
        pageSize = ListTenantsQuery.DefaultPageSize;
        var errorList = new List<ValidationErrorItemResponse>();

        if (query.TryGetValue("page", out var pageValues))
        {
            if (pageValues.Count != 1
                || !int.TryParse(pageValues[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out page)
                || page < 1)
            {
                errorList.Add(new ValidationErrorItemResponse(
                    "page",
                    "range",
                    "page must be an integer between 1 and 2147483647."));
            }
        }

        if (query.TryGetValue("pageSize", out var pageSizeValues))
        {
            if (pageSizeValues.Count != 1
                || !int.TryParse(pageSizeValues[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out pageSize)
                || pageSize < 1
                || pageSize > ListTenantsQuery.MaxPageSize)
            {
                errorList.Add(new ValidationErrorItemResponse(
                    "pageSize",
                    "range",
                    $"pageSize must be between 1 and {ListTenantsQuery.MaxPageSize}."));
            }
        }

        errors = errorList;
        return errorList.Count == 0;
    }

    public static void ConfigureJwtBearerEvents(JwtBearerOptions options)
    {
        options.Events = new JwtBearerEvents
        {
            OnTokenValidated = context =>
            {
                AdminIdentityClaimsValidator.Validate(context);
                return Task.CompletedTask;
            },
            OnChallenge = async context =>
            {
                context.HandleResponse();
                await AdminProblemDetailsWriter.WriteUnauthorizedAsync(context.HttpContext);
            },
            OnForbidden = async context =>
            {
                await AdminProblemDetailsWriter.WriteForbiddenAsync(context.HttpContext);
            }
        };
    }
}
