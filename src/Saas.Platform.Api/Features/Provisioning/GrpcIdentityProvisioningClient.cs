using Grpc.Core;
using Grpc.Net.Client;
using Saas.Contracts.PlatformIdentity.V1;

namespace Saas.Platform.Api.Features.Provisioning;

/// <summary>
/// Cliente gRPC hacia Identity (<c>ProvisionInitialClinicAdmin</c>) reutilizando el contrato
/// congelado v1 con autenticación <c>x-internal-service-key</c> y deadline configurable (PLAT-05C).
/// </summary>
internal sealed class GrpcIdentityProvisioningClient(
    IdentityPreparationOptions options,
    TimeProvider timeProvider,
    ILogger<GrpcIdentityProvisioningClient> logger)
    : IIdentityProvisioningGrpcClient, IDisposable
{
    private readonly Lock _sync = new();
    private GrpcChannel? _channel;
    private IdentityProvisioningService.IdentityProvisioningServiceClient? _client;

    public Task<GrpcProvisioningCallResult<ProvisionInitialClinicAdminResponse>> ProvisionInitialClinicAdminAsync(
        ProvisionInitialClinicAdminRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        var deadlineUtc = timeProvider.GetUtcNow().UtcDateTime.Add(options.Deadline);

        return GrpcProvisioningErrorClassifier.ExecuteGrpcCallAsync(
            async (metadata, deadline, ct) =>
            {
                var client = GetOrCreateClient();
                var callOptions = new CallOptions(headers: metadata, deadline: deadline, cancellationToken: ct);
                return await client.ProvisionInitialClinicAdminAsync(request, callOptions);
            },
            options.InternalServiceKey,
            deadlineUtc,
            "IDENTITY",
            logger,
            cancellationToken);
    }

    private IdentityProvisioningService.IdentityProvisioningServiceClient GetOrCreateClient()
    {
        lock (_sync)
        {
            if (_client is not null)
            {
                return _client;
            }

            _channel = GrpcTlsChannelFactory.CreateChannel(
                options.GrpcAddress,
                options.ServerCaCertificatePath,
                options.AllowCleartextHttp2,
                logger);
            _client = new IdentityProvisioningService.IdentityProvisioningServiceClient(_channel);
            return _client;
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            _client = null;
            _channel?.Dispose();
            _channel = null;
        }
    }
}
