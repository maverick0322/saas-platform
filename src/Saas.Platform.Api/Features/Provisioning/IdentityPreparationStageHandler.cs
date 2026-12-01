using Saas.Contracts.PlatformIdentity.V1;
using Saas.Platform.Api.Domain;

namespace Saas.Platform.Api.Features.Provisioning;

/// <summary>
/// Ejecutor de la etapa <c>IdentityPreparation</c> (PLAT-05C).
/// Reutiliza el contrato congelado <c>IdentityProvisioningService.ProvisionInitialClinicAdmin</c>
/// y exige evidencia válida del administrador inicial antes de confirmar la etapa.
/// </summary>
internal sealed class IdentityPreparationStageHandler(
    IIdentityProvisioningGrpcClient grpcClient,
    ILogger<IdentityPreparationStageHandler> logger)
{
    public async Task<ProvisioningStageResult> ExecuteAsync(
        ProvisioningStageContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        if (!HasValidPreconditions(context, out var preconditionError))
        {
            return preconditionError!;
        }

        var expectedTenantId = context.TenantId.ToString("D");
        var request = new ProvisionInitialClinicAdminRequest
        {
            TenantId = expectedTenantId,
            ProvisioningRequestId = context.ProvisioningRequestId,
            ClinicSlug = context.TenantPublicId,
            ClinicName = context.TenantName,
            AdminFullName = context.InitialAdminFullName,
            AdminEmail = context.InitialAdminEmail
        };

        var callResult = await grpcClient.ProvisionInitialClinicAdminAsync(request, cancellationToken);
        if (!callResult.Succeeded)
        {
            return callResult.Failure!;
        }

        return EvaluateResponse(callResult.Response!, expectedTenantId, context.ProvisioningRequestId, context.OperationId);
    }

    private ProvisioningStageResult EvaluateResponse(
        ProvisionInitialClinicAdminResponse response,
        string expectedTenantId,
        string expectedRequestId,
        Guid operationId)
    {
        if (response.Status != ProvisioningStatus.Ready)
        {
            return IncompatibleResponse("Identity provisioning did not return PROVISIONING_STATUS_READY.");
        }

        if (!Guid.TryParse(response.TenantId, out var responseTenantId)
            || !string.Equals(responseTenantId.ToString("D"), expectedTenantId, StringComparison.Ordinal)
            || !string.Equals(response.ProvisioningRequestId, expectedRequestId, StringComparison.Ordinal))
        {
            return IncompatibleResponse("Identity provisioning response identifiers did not match the provisioning request.");
        }

        if (!response.TemporaryPasswordEmailSent)
        {
            return IncompatibleResponse("Identity provisioning did not confirm temporary password delivery.");
        }

        if (!TryValidateInitialAdminAccountId(response.InitialAdminAccountId, out var canonicalAdminId))
        {
            return IncompatibleResponse("Identity provisioning returned an empty or invalid initial_admin_account_id.");
        }

        logger.LogInformation(
            "Confirmed IdentityPreparation for tenant {TenantId} operation {OperationId} (InitialAdminAccountId={InitialAdminAccountId}).",
            expectedTenantId,
            operationId,
            canonicalAdminId);

        return new ProvisioningStageResult(
            ProvisioningStageOutcomeKind.StageVerified,
            TechnicalReference: canonicalAdminId);
    }

    private static bool HasValidPreconditions(
        ProvisioningStageContext context,
        out ProvisioningStageResult? error)
    {
        if (context.TenantId == Guid.Empty
            || string.IsNullOrWhiteSpace(context.ProvisioningRequestId)
            || string.IsNullOrWhiteSpace(context.TenantPublicId)
            || string.IsNullOrWhiteSpace(context.TenantName)
            || string.IsNullOrWhiteSpace(context.InitialAdminFullName)
            || string.IsNullOrWhiteSpace(context.InitialAdminEmail))
        {
            error = new ProvisioningStageResult(
                ProvisioningStageOutcomeKind.TerminalFailure,
                ErrorCode: "IDENTITY_PRECONDITION_FAILED",
                ErrorSummary: "Tenant or initial administrator payload is incomplete for Identity provisioning.");
            return false;
        }

        if (string.IsNullOrWhiteSpace(context.InfrastructureResourceRef)
            || string.IsNullOrWhiteSpace(context.ClinicalMigrationVersion))
        {
            error = new ProvisioningStageResult(
                ProvisioningStageOutcomeKind.TerminalFailure,
                ErrorCode: "IDENTITY_PRECONDITION_FAILED",
                ErrorSummary: "Prior provisioning stage references are required before IdentityPreparation.");
            return false;
        }

        error = null;
        return true;
    }

    private static bool TryValidateInitialAdminAccountId(string? rawAccountId, out string canonicalAccountId)
    {
        canonicalAccountId = string.Empty;
        if (string.IsNullOrWhiteSpace(rawAccountId))
        {
            return false;
        }

        if (!Guid.TryParse(rawAccountId.Trim(), out var parsedId) || parsedId == Guid.Empty)
        {
            return false;
        }

        var canonical = parsedId.ToString("D");
        try
        {
            var sanitized = TenantProvisioningOperation.SanitizeTechnicalReference(canonical);
            if (string.IsNullOrWhiteSpace(sanitized))
            {
                return false;
            }

            canonicalAccountId = sanitized;
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static ProvisioningStageResult IncompatibleResponse(string summary)
        => new(
            ProvisioningStageOutcomeKind.TerminalFailure,
            ErrorCode: "IDENTITY_INCOMPATIBLE_RESPONSE",
            ErrorSummary: summary);
}
