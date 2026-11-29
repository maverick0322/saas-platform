using Saas.Contracts.PlatformIdentity.V1;

namespace Saas.Platform.Api.Features.Provisioning;

internal interface IIdentityProvisioningGrpcClient
{
    Task<GrpcProvisioningCallResult<ProvisionInitialClinicAdminResponse>> ProvisionInitialClinicAdminAsync(
        ProvisionInitialClinicAdminRequest request,
        CancellationToken cancellationToken);
}
