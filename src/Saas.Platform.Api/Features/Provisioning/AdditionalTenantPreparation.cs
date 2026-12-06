using Grpc.Net.Client;
using Saas.Contracts.TenantPreparation.V1;

namespace Saas.Platform.Api.Features.Provisioning;

public sealed class TenantPreparationProviderOptions
{
    public ServiceDistributionSecretOptions DistributionSecret { get; set; } = new();
    public string GrpcAddress { get; set; } = string.Empty;
    public string ServerCaCertificatePath { get; set; } = string.Empty;
    public string ServiceKeyFilePath { get; set; } = string.Empty;
    public int TimeoutSeconds { get; set; } = 60;

    internal string LoadKey() => File.ReadAllText(ServiceKeyFilePath).Trim();
}

internal interface IAdditionalTenantPreparation
{
    Task<ProvisioningStageResult?> PrepareAsync(ProvisioningStageContext context, CancellationToken cancellationToken);
}

internal sealed class AdditionalTenantPreparation : IAdditionalTenantPreparation, IDisposable
{
    private readonly Dictionary<string, (GrpcChannel Channel, string Key, TimeSpan Timeout)> providers = new(StringComparer.Ordinal);
    private readonly ILogger<AdditionalTenantPreparation> logger;
    private readonly TimeProvider clock;

    public AdditionalTenantPreparation(CloudNativePgOptions options, TimeProvider clock, ILogger<AdditionalTenantPreparation> logger)
    {
        this.logger = logger;
        this.clock = clock;
        try
        {
            foreach (var (name, provider) in options.ServiceDatabases.PreparationProviders)
            {
                var key = provider.LoadKey();
                var channel = GrpcTlsChannelFactory.CreateChannel(provider.GrpcAddress, provider.ServerCaCertificatePath, logger, requireSan: true);
                providers.Add(name, (channel, key, TimeSpan.FromSeconds(provider.TimeoutSeconds)));
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public async Task<ProvisioningStageResult?> PrepareAsync(ProvisioningStageContext context, CancellationToken ct)
    {
        foreach (var (service, provider) in providers)
        {
            var client = new TenantPreparationService.TenantPreparationServiceClient(provider.Channel);
            var request = new EnsureTenantReadyRequest
            {
                TenantId = context.TenantId.ToString("D"),
                OperationId = context.OperationId.ToString("D")
            };
            var result = await GrpcProvisioningErrorClassifier.ExecuteGrpcCallAsync(
                async (headers, deadline, cancellation) =>
                {
                    using var call = client.EnsureTenantReadyAsync(request, headers, deadline, cancellation);
                    return await call.ResponseAsync;
                }, provider.Key, clock.GetUtcNow().UtcDateTime.Add(provider.Timeout),
                service.ToUpperInvariant(), logger, ct);
            if (!result.Succeeded)
            {
                return result.Failure;
            }

            var reply = result.Response!;
            if (!IsReady(reply, request, service))
            {
                return new ProvisioningStageResult(
                    ProvisioningStageOutcomeKind.TerminalFailure,
                    ErrorCode: "TENANT_PREPARATION_INCOMPATIBLE_RESPONSE",
                    ErrorSummary: "A service returned an incompatible preparation response.");
            }
        }

        return null;
    }

    private static bool IsReady(EnsureTenantReadyResponse reply, EnsureTenantReadyRequest request, string service) =>
        reply.TenantBound && reply.TenantId == request.TenantId &&
        reply.OperationId == request.OperationId && reply.Service == service &&
        reply.MigrationVersion.Length is > 0 and <= 128 &&
        reply.MigrationVersion.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '_');

    public void Dispose()
    {
        foreach (var provider in providers.Values)
        {
            provider.Channel.Dispose();
        }
    }
}
