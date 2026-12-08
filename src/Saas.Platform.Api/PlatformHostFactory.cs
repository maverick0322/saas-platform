using System.IdentityModel.Tokens.Jwt;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.IdentityModel.Tokens;
using Saas.Platform.Api.Features.Bi;
using Saas.Platform.Api.Features.Plans.CreatePlan;
using Saas.Platform.Api.Features.Plans.GetPlanById;
using Saas.Platform.Api.Features.Plans.ListPlans;
using Saas.Platform.Api.Features.Audit;
using Saas.Platform.Api.Features.Provisioning;
using Saas.Platform.Api.Features.Tenants.AdminHttp;
using Saas.Platform.Api.Features.Tenants.GetTenantAccessState;
using Saas.Platform.Api.Features.Tenants.DeletePendingTenant;
using Saas.Platform.Api.Features.Tenants.GetTenantById;
using Saas.Platform.Api.Features.Tenants.GetTenantSubscription;
using Saas.Platform.Api.Features.Tenants.ListTenants;
using Saas.Platform.Api.Features.Tenants.ReactivateTenant;
using Saas.Platform.Api.Features.Tenants.RegisterTenant;
using Saas.Platform.Api.Features.Tenants.SuspendTenant;
using Saas.Platform.Api.Features.Tenants.UpdateTenantAdminData;
using Saas.Platform.Api.Features.Tenants.UpdateTenantBillingApplicability;
using Saas.Platform.Api.Features.Tenants.UpdateTenantQuota;
using Saas.Platform.Api.Features.Tenants.UpsertTenantSubscription;
using Saas.Platform.Api.Persistence;

namespace Saas.Platform.Api;

public enum PlatformRuntimeMode
{
    Api = 0,
    Worker = 1,
    ResumeOperation = 2,
    BackfillServiceDatabases = 3
}

/// <summary>
/// Separa la composición de ejecución de la API pública HTTP (+ gRPC interno opcional) y del
/// proceso trabajador de aprovisionamiento dentro del mismo binario/imagen de Platform (ADR-0003).
/// </summary>
public static class PlatformHostFactory
{
    public static PlatformRuntimeMode ResolveRuntimeMode(string[] args, IConfiguration? configuration = null)
    {
        foreach (var arg in args)
        {
            if (string.Equals(arg, "--mode=backfill-service-databases", StringComparison.OrdinalIgnoreCase))
            {
                return PlatformRuntimeMode.BackfillServiceDatabases;
            }

            if (string.Equals(arg, "--mode=resume-operation", StringComparison.OrdinalIgnoreCase))
            {
                return PlatformRuntimeMode.ResumeOperation;
            }

            if (string.Equals(arg, "--mode=worker", StringComparison.OrdinalIgnoreCase))
            {
                return PlatformRuntimeMode.Worker;
            }

            if (string.Equals(arg, "--mode=api", StringComparison.OrdinalIgnoreCase))
            {
                return PlatformRuntimeMode.Api;
            }
        }

        var rawMode = configuration?["Platform:RuntimeMode"]
            ?? Environment.GetEnvironmentVariable("Platform__RuntimeMode");

        if (string.Equals(rawMode, "Worker", StringComparison.OrdinalIgnoreCase))
        {
            return PlatformRuntimeMode.Worker;
        }

        return PlatformRuntimeMode.Api;
    }

    public static bool TryResolveOperationIdArg(string[] args, out Guid operationId)
    {
        operationId = Guid.Empty;
        foreach (var arg in args)
        {
            const string prefix = "--operation-id=";
            if (arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                var rawId = arg[prefix.Length..].Trim();
                return Guid.TryParse(rawId, out operationId) && operationId != Guid.Empty;
            }
        }

        return false;
    }

    public static WebApplication CreateApiApplication(
        string[] args,
        Action<WebApplicationBuilder>? configureBuilder = null)
    {
        var builder = WebApplication.CreateBuilder(args);

        builder.Services.AddSingleton(TimeProvider.System);

        builder.Services.AddDbContext<PlatformDbContext>(options =>
        {
            var connectionString = builder.Configuration.GetConnectionString("PlatformDatabase");
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                throw new InvalidOperationException(
                    "Connection string 'PlatformDatabase' is not configured. Provide it via standard configuration or external secrets.");
            }

            options.UseNpgsql(
                connectionString,
                npgsqlOptions => npgsqlOptions.MigrationsHistoryTable(
                    PlatformDbContext.MigrationsHistoryTableName,
                    PlatformDbContext.SchemaName));
        });

        builder.Services.AddScoped<RegisterTenantHandler>();
        builder.Services.AddScoped<GetTenantByIdHandler>();
        builder.Services.AddScoped<ListTenantsHandler>();
        builder.Services.AddScoped<UpdateTenantAdminDataHandler>();
        builder.Services.AddScoped<UpdateTenantQuotaHandler>();
        builder.Services.AddScoped<UpdateTenantBillingApplicabilityHandler>();
        builder.Services.AddScoped<SuspendTenantHandler>();
        builder.Services.AddScoped<ReactivateTenantHandler>();
        builder.Services.AddScoped<DeletePendingTenantHandler>();
        builder.Services.AddScoped<GovernanceAuditService>();
        builder.Services.AddScoped<CreatePlanHandler>();
        builder.Services.AddScoped<GetPlanByIdHandler>();
        builder.Services.AddScoped<ListPlansHandler>();
        builder.Services.AddScoped<GetTenantSubscriptionHandler>();
        builder.Services.AddScoped<UpsertTenantSubscriptionHandler>();
        builder.Services.AddScoped<GetTenantsByOperationalStateAggregateHandler>();
        builder.Services.AddScoped<GetContractedCapacityAggregateHandler>();

        configureBuilder?.Invoke(builder);

        var adminApiOptions = new AdminApiOptions();
        builder.Configuration.GetSection(AdminApiOptions.SectionName).Bind(adminApiOptions);

        if (adminApiOptions.Enabled)
        {
            ConfigureAdminHttpSecurity(builder);
        }

        var (internalGrpcOptions, internalGrpcCertificate) = ConfigureInternalGrpcServer(builder);

        builder.Services
            .AddHealthChecks()
            .AddCheck("self", () => HealthCheckResult.Healthy("Process is running."), tags: ["live", "ready"]);

        WebApplication app;
        try
        {
            app = builder.Build();
        }
        catch
        {
            internalGrpcCertificate?.Dispose();
            throw;
        }

        if (internalGrpcCertificate is not null)
        {
            app.Lifetime.ApplicationStopped.Register(internalGrpcCertificate.Dispose);
        }

        if (adminApiOptions.Enabled)
        {
            app.UseAuthentication();
            app.UseAuthorization();
        }

        // Technical health endpoints remain anonymous and available in all API host configurations.
        // ProvisioningWorkerHostedService is intentionally excluded from the public API host (ADR-0003).
        app.MapHealthChecks("/health/live", new HealthCheckOptions
        {
            Predicate = check => check.Tags.Contains("live"),
            ResponseWriter = (context, report) => WriteHealthResponseAsync(context, report, probe: "live", scope: "process-only")
        });

        app.MapHealthChecks("/health/ready", new HealthCheckOptions
        {
            Predicate = check => check.Tags.Contains("ready"),
            ResponseWriter = (context, report) => WriteHealthResponseAsync(context, report, probe: "ready", scope: "process-only")
        });

        if (adminApiOptions.Enabled)
        {
            app.MapAdminTenantEndpoints();
            app.MapAdminPlanEndpoints();
            app.MapAdminTenantSubscriptionEndpoints();
            app.MapAdminBiEndpoints();
            app.MapAdminAuditEndpoints();
        }

        if (internalGrpcOptions.Enabled)
        {
            app.MapGrpcService<TenantAccessGrpcService>();
        }

        app.Logger.LogInformation(
            "Saas.Platform.Api initialized (AdminApi={AdminApiEnabled}, InternalGrpc={InternalGrpcEnabled}, GrpcPort={GrpcPort}).",
            adminApiOptions.Enabled,
            internalGrpcOptions.Enabled,
            internalGrpcOptions.Port);

        return app;
    }

    public static IHost CreateWorkerHost(
        string[] args,
        Action<IServiceCollection>? configureServices = null)
        => BuildProvisioningHost(args, includeHostedWorkerService: true, configureServices);

    public static IHost CreateResumeOperationHost(
        string[] args,
        Action<IServiceCollection>? configureServices = null)
        => BuildProvisioningHost(args, includeHostedWorkerService: false, configureServices);

    private static IHost BuildProvisioningHost(
        string[] args,
        bool includeHostedWorkerService,
        Action<IServiceCollection>? configureServices)
    {
        var builder = Host.CreateApplicationBuilder(args);

        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddDbContext<PlatformDbContext>(options =>
        {
            var connectionString = builder.Configuration.GetConnectionString("PlatformDatabase");
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                throw new InvalidOperationException(
                    "Connection string 'PlatformDatabase' is not configured. Provide it via standard configuration or external secrets.");
            }

            options.UseNpgsql(
                connectionString,
                npgsqlOptions => npgsqlOptions.MigrationsHistoryTable(
                    PlatformDbContext.MigrationsHistoryTableName,
                    PlatformDbContext.SchemaName));
        });

        var workerOptions = new ProvisioningWorkerOptions();
        builder.Configuration.GetSection(ProvisioningWorkerOptions.SectionName).Bind(workerOptions);
        workerOptions.Validate();

        builder.Services.AddSingleton(workerOptions);

        switch (workerOptions.Mode)
        {
            case ProvisioningExecutionMode.Unconfigured:
                builder.Services.AddSingleton<IProvisioningStageExecutor, UnconfiguredProvisioningStageExecutor>();
                break;

            case ProvisioningExecutionMode.CloudNativePg:
            {
                var cnpgOptions = new CloudNativePgOptions();
                builder.Configuration.GetSection(CloudNativePgOptions.SectionName).Bind(cnpgOptions);
                cnpgOptions.Validate();
                if (builder.Environment.IsProduction() && cnpgOptions.ServiceDatabases.Enabled &&
                    cnpgOptions.ServiceDatabases.PreparationProviders.Count == 0)
                {
                    throw new InvalidOperationException("Production provisioning requires preparation providers for all six service databases.");
                }

                var clinicalOptions = new ClinicalPreparationOptions();
                builder.Configuration.GetSection(ClinicalPreparationOptions.SectionName).Bind(clinicalOptions);
                clinicalOptions.Validate(cnpgOptions);

                var identityOptions = new IdentityPreparationOptions();
                builder.Configuration.GetSection(IdentityPreparationOptions.SectionName).Bind(identityOptions);
                identityOptions.Validate();
                foreach (var provider in cnpgOptions.ServiceDatabases.PreparationProviders.Values)
                {
                    var preparationKey = provider.LoadKey();
                    if (string.Equals(preparationKey, clinicalOptions.InternalServiceKey, StringComparison.Ordinal) ||
                        string.Equals(preparationKey, identityOptions.InternalServiceKey, StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException("Preparation credentials must be independent for each provider.");
                    }
                }

                builder.Services.AddSingleton(cnpgOptions);
                builder.Services.AddSingleton(clinicalOptions);
                builder.Services.AddSingleton(identityOptions);
                builder.Services.AddSingleton<IKubernetesClientAccessor, KubernetesInClusterClientAccessor>();
                builder.Services.AddSingleton<ICloudNativePgClusterClient, KubernetesCloudNativePgClusterClient>();
                builder.Services.AddSingleton<ICloudNativePgServiceDatabaseResourcesClient, KubernetesCloudNativePgServiceDatabaseResourcesClient>();
                builder.Services.AddSingleton<IServiceDatabaseSqlVerifier, NpgsqlServiceDatabaseSqlVerifier>();
                builder.Services.AddSingleton<IAdditionalTenantPreparation, AdditionalTenantPreparation>();
                builder.Services.AddSingleton<CloudNativePgServiceDatabasesStageHandler>();
                builder.Services.AddSingleton<ClinicalEncryptionKeyProvisioner>();
                builder.Services.AddSingleton<ClinicalKeyBackupEvidenceValidator>();
                builder.Services.AddSingleton<IClinicalProvisioningGrpcClient, GrpcClinicalProvisioningClient>();
                builder.Services.AddSingleton<ClinicalPreparationStageHandler>();
                builder.Services.AddSingleton<IIdentityProvisioningGrpcClient, GrpcIdentityProvisioningClient>();
                builder.Services.AddSingleton<IdentityPreparationStageHandler>();
                var requireEvidence = builder.Environment.IsProduction();
                builder.Services.AddSingleton<IProvisioningStageExecutor>(services =>
                    ActivatorUtilities.CreateInstance<CloudNativePgProvisioningStageExecutor>(services, requireEvidence));
                break;
            }

            default:
                throw new InvalidOperationException($"Unsupported ProvisioningWorker:Mode '{workerOptions.Mode}'.");
        }

        builder.Services.AddScoped<ProvisioningLeaseStore>();
        builder.Services.AddScoped<ProvisioningOperationProcessor>();
        builder.Services.AddScoped<ResumeProvisioningOperationHandler>();
        builder.Services.AddScoped<BackfillServiceDatabasesHandler>();

        if (includeHostedWorkerService)
        {
            builder.Services.AddHostedService<ProvisioningWorkerHostedService>();
        }

        configureServices?.Invoke(builder.Services);

        return builder.Build();
    }

    private static (InternalGrpcOptions Options, System.Security.Cryptography.X509Certificates.X509Certificate2? Certificate)
        ConfigureInternalGrpcServer(WebApplicationBuilder builder)
    {
        var internalGrpcOptions = InternalGrpcOptions.FromConfiguration(builder.Configuration);
        if (!internalGrpcOptions.Enabled)
        {
            return (internalGrpcOptions, null);
        }

        var httpPort = builder.Configuration.GetValue("Ports:Http", InternalGrpcOptions.DefaultHttpPort);
        internalGrpcOptions.ValidateWhenEnabled(httpPort);

        var serverCertificate = InternalGrpcServerCertificateLoader.Load(internalGrpcOptions, TimeProvider.System);
        try
        {
            builder.WebHost.ConfigureKestrel(kestrelOptions =>
            {
                kestrelOptions.ListenAnyIP(httpPort, listen => listen.Protocols = HttpProtocols.Http1);
                kestrelOptions.ListenAnyIP(internalGrpcOptions.Port, listen =>
                {
                    listen.Protocols = HttpProtocols.Http2;
                    listen.UseHttps(serverCertificate);
                });
            });

            builder.Services.AddSingleton(internalGrpcOptions);
            builder.Services.AddSingleton(InternalGrpcConsumerAuthenticator.Create(internalGrpcOptions));
            builder.Services.AddScoped<GetTenantAccessStateHandler>();
            builder.Services.AddGrpc();

            return (internalGrpcOptions, serverCertificate);
        }
        catch
        {
            serverCertificate.Dispose();
            throw;
        }
    }

    private static void ConfigureAdminHttpSecurity(WebApplicationBuilder builder)
    {
        var jwtOptions = new JwtValidationOptions();
        builder.Configuration.GetSection(JwtValidationOptions.SectionName).Bind(jwtOptions);
        var signingKey = jwtOptions.ValidateAndCreateSigningKey(builder.Configuration);

        var identityAuthOptions = new IdentityAuthOptions();
        builder.Configuration.GetSection(IdentityAuthOptions.SectionName).Bind(identityAuthOptions);
        var identityBaseUri = identityAuthOptions.ValidateAndGetBaseUri();

        JwtSecurityTokenHandler.DefaultMapInboundClaims = false;

        builder.Services
            .AddAuthentication(options =>
            {
                options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
                options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
                options.DefaultForbidScheme = JwtBearerDefaults.AuthenticationScheme;
            })
            .AddJwtBearer(options =>
            {
                options.MapInboundClaims = false;
                options.RequireHttpsMetadata = false;
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidIssuer = jwtOptions.Issuer,
                    ValidateAudience = true,
                    ValidAudience = jwtOptions.Audience,
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = signingKey,
                    RequireSignedTokens = true,
                    ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
                    ValidateLifetime = true,
                    RequireExpirationTime = true,
                    ClockSkew = TimeSpan.FromSeconds(JwtValidationOptions.DefaultClockSkewSeconds),
                    RoleClaimType = "role"
                };

                TenantAdminEndpoints.ConfigureJwtBearerEvents(options);
            });

        builder.Services.AddAuthorizationBuilder()
            .AddPolicy(AdminAuthPolicies.SuperAdmin, policy =>
            {
                policy.RequireAuthenticatedUser();
                policy.RequireRole(IdentityClosedRoles.SuperAdmin);
            });

        builder.Services
            .AddHttpClient<IIdentityAccountVerifier, IdentityMeAccountVerifier>(client =>
            {
                client.BaseAddress = identityBaseUri;
                client.Timeout = TimeSpan.FromSeconds(identityAuthOptions.TimeoutSeconds);
                client.MaxResponseContentBufferSize = IdentityMeAccountVerifier.MaxResponseBytes;
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(2)
            });
    }

    private static Task WriteHealthResponseAsync(HttpContext context, HealthReport report, string probe, string scope)
    {
        context.Response.ContentType = "application/json; charset=utf-8";

        var payload = new
        {
            status = report.Status.ToString(),
            service = "saas-platform",
            probe,
            scope
        };

        return context.Response.WriteAsync(JsonSerializer.Serialize(payload), context.RequestAborted);
    }
}
