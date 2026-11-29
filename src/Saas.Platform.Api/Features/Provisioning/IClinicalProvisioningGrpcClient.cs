using Saas.Contracts.PlatformClinical.V1;

namespace Saas.Platform.Api.Features.Provisioning;

internal interface IClinicalProvisioningGrpcClient
{
    Task<GrpcProvisioningCallResult<EnsureClinicalTenantReadyResponse>> EnsureClinicalTenantReadyAsync(
        EnsureClinicalTenantReadyRequest request,
        CancellationToken cancellationToken);
}
