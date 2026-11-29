using Grpc.Core;
using Grpc.Net.Client;
using Saas.Contracts.PlatformClinical.V1;

namespace Saas.Platform.Api.Features.Provisioning;

/// <summary>
/// Cliente gRPC TLS hacia Clinical (<c>EnsureClinicalTenantReady</c>) con autenticación
/// exclusiva mediante <c>x-internal-service-key</c> y deadline configurable (PLAT-05C).
/// </summary>
internal sealed class GrpcClinicalProvisioningClient(
    ClinicalPreparationOptions options,
    TimeProvider timeProvider,
    ILogger<GrpcClinicalProvisioningClient> logger)
    : IClinicalProvisioningGrpcClient, IDisposable
{
    private readonly Lock _sync = new();
    private GrpcChannel? _channel;
    private ClinicalProvisioningService.ClinicalProvisioningServiceClient? _client;

    public Task<GrpcProvisioningCallResult<EnsureClinicalTenantReadyResponse>> EnsureClinicalTenantReadyAsync(
        EnsureClinicalTenantReadyRequest request,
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
                return await client.EnsureClinicalTenantReadyAsync(request, callOptions);
            },
            options.InternalServiceKey,
            deadlineUtc,
            "CLINICAL",
            logger,
            cancellationToken);
    }

    private ClinicalProvisioningService.ClinicalProvisioningServiceClient GetOrCreateClient()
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
                allowCleartextHttp2: false,
                logger);
            _client = new ClinicalProvisioningService.ClinicalProvisioningServiceClient(_channel);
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
