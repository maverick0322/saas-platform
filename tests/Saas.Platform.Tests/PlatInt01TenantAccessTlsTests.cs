using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Saas.Contracts.PlatformIdentity.V1;
using Saas.Platform.Api;
using Saas.Platform.Api.Domain;
using Saas.Platform.Api.Features.Provisioning;
using Saas.Platform.Api.Features.Tenants.GetTenantAccessState;
using Saas.Platform.Api.Features.Tenants.RegisterTenant;
using Xunit;
using DomainState = Saas.Platform.Api.Domain.TenantOperationalState;
using ProtoState = Saas.Contracts.PlatformIdentity.V1.TenantOperationalState;

namespace Saas.Platform.Tests;

public sealed class PlatInt01TenantAccessTlsTests(PostgreSqlFixture fixture) : IClassFixture<PostgreSqlFixture>
{
    private static readonly Method<GetTenantAccessStateRequest, GetTenantAccessStateResponse> GetTenantAccessStateMethod =
        new(
            MethodType.Unary,
            "vital.platform_identity.v1.TenantAccessService",
            "GetTenantAccessState",
            Marshallers.Create(r => r.ToByteArray(), GetTenantAccessStateRequest.Parser.ParseFrom),
            Marshallers.Create(r => r.ToByteArray(), GetTenantAccessStateResponse.Parser.ParseFrom));

    [Fact]
    public async Task TlsListener_AllowsIdentityAndClinicalWithIndependentCredentials_PreservesPlat07AndHealthChecks()
    {
        var ct = TestContext.Current.CancellationToken;
        var dbConn = await CreateMigratedDbAsync("pos", ct);
        var clock = new FixedTimeProvider(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));

        var tenant = await SeedTenantAsync(dbConn, "clinica-int01", "Clínica INT01", 25, DomainState.Activa, assignValidPlan: true, clock, ct);

        var identityKey = InternalGrpcTestPkiBundle.GenerateCredential();
        var clinicalKey = InternalGrpcTestPkiBundle.GenerateCredential();
        var extraKeys = new[] { "Agenda", "Documents", "Prescription" }
            .ToDictionary(consumer => consumer, _ => InternalGrpcTestPkiBundle.GenerateCredential());
        using var pki = InternalGrpcTestPkiBundle.Create(includeLoopbackIpSan: false);
        var (httpPort, grpcPort) = AllocateTwoDistinctPorts();

        var app = StartApiHost(
            dbConn,
            httpPort,
            grpcPort,
            pki.ServerCertificatePath,
            pki.ServerPrivateKeyPath,
            identityKey,
            clinicalKey,
            clock, extraKeys);
        await app.StartAsync(ct);

        try
        {
            using var channel = pki.CreateTrustedChannel(grpcPort);
            var invoker = channel.CreateCallInvoker();

            var byUuidIdentity = await CallAsync(invoker, new GetTenantAccessStateRequest { TenantId = tenant.Id.ToString("D") }, identityKey, ct);
            var byUuidClinical = await CallAsync(invoker, new GetTenantAccessStateRequest { TenantId = tenant.Id.ToString("D") }, clinicalKey, ct);
            var bySlugClinical = await CallAsync(invoker, new GetTenantAccessStateRequest { Slug = "clinica-int01" }, clinicalKey, ct);

            Assert.Equal(ProtoState.Activa, byUuidIdentity.State);
            Assert.True(byUuidIdentity.MayAuthenticate);
            Assert.Equal(25, byUuidIdentity.MaxActiveAccounts);
            Assert.Equal(byUuidIdentity, byUuidClinical);
            Assert.Equal(byUuidIdentity, bySlugClinical);
            foreach (var key in extraKeys.Values)
            {
                var response = await CallAsync(invoker, new GetTenantAccessStateRequest { TenantId = tenant.Id.ToString("D") }, key, ct);
                Assert.Equal(byUuidIdentity, response);
            }

            using var httpClient = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{httpPort}") };
            Assert.Equal(HttpStatusCode.OK, (await httpClient.GetAsync("/health/live", ct)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await httpClient.GetAsync("/health/ready", ct)).StatusCode);

            // Correct server identity with an untrusted CA.
            using var untrustedCa = InternalGrpcTestPkiBundle.Create();
            using var untrustedChannel = GrpcTlsChannelFactory.CreateChannel($"https://localhost:{grpcPort}", untrustedCa.CaCertificatePath, NullLogger.Instance);
            await Assert.ThrowsAsync<RpcException>(() =>
                CallAsync(untrustedChannel.CreateCallInvoker(), new GetTenantAccessStateRequest { Slug = "clinica-int01" }, identityKey, ct));

            // Same listener and CA as localhost, but the certificate has no loopback IP SAN.
            using var wrongHostChannel = pki.CreateTrustedChannel(grpcPort, host: "127.0.0.1");
            var wrongHost = await Assert.ThrowsAsync<RpcException>(() =>
                CallAsync(wrongHostChannel.CreateCallInvoker(), new GetTenantAccessStateRequest { Slug = "clinica-int01" }, identityKey, ct));
            Assert.IsType<AuthenticationException>(wrongHost.Status.DebugException?.GetBaseException());

            // Plaintext h2c attempt against TLS listener is rejected (no h2c fallback)
            using var h2cChannel = GrpcChannel.ForAddress($"http://127.0.0.1:{grpcPort}");
            await Assert.ThrowsAsync<RpcException>(() =>
                CallAsync(h2cChannel.CreateCallInvoker(), new GetTenantAccessStateRequest { Slug = "clinica-int01" }, identityKey, ct));
        }
        finally
        {
            await app.StopAsync(ct);
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task TlsListenerDisabled_StartsWithoutTlsOrConsumerCredentials()
    {
        var ct = TestContext.Current.CancellationToken;
        var (httpPort, _) = AllocateTwoDistinctPorts();

        var app = PlatformHostFactory.CreateApiApplication(
            [
                "--ConnectionStrings:PlatformDatabase=Host=127.0.0.1;Port=5432;Database=unused;Username=unused",
                $"--urls=http://127.0.0.1:{httpPort}",
                "--InternalGrpc:Enabled=false"
            ]);
        await app.StartAsync(ct);

        try
        {
            using var httpClient = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{httpPort}") };
            Assert.Equal(HttpStatusCode.OK, (await httpClient.GetAsync("/health/live", ct)).StatusCode);
        }
        finally
        {
            await app.StopAsync(ct);
            await app.DisposeAsync();
        }
    }

    [Fact]
    public void StartupValidation_RejectsInvalidTlsCertificatesAndConsumerConfigurations()
    {
        var validIdentityKey = InternalGrpcTestPkiBundle.GenerateCredential();
        var validClinicalKey = InternalGrpcTestPkiBundle.GenerateCredential();
        using var validPki = InternalGrpcTestPkiBundle.Create();
        var clock = new FixedTimeProvider(DateTimeOffset.UtcNow);

        // 1. Missing certificate or private key files
        AssertStartupFails(new()
        {
            ["InternalGrpc:ServerCertificatePath"] = Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.crt"),
            ["InternalGrpc:ServerPrivateKeyPath"] = validPki.ServerPrivateKeyPath,
            ["InternalGrpc:Consumers:Identity:ServiceKey"] = validIdentityKey
        });
        AssertStartupFails(new()
        {
            ["InternalGrpc:ServerCertificatePath"] = validPki.ServerCertificatePath,
            ["InternalGrpc:ServerPrivateKeyPath"] = Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.key"),
            ["InternalGrpc:Consumers:Identity:ServiceKey"] = validIdentityKey
        });

        // 2. Mismatched cert/key, expired, not-yet-valid, wrong EKU, CA=true, missing SAN
        using var mismatched = InternalGrpcTestPkiBundle.Create(mismatchPrivateKey: true);
        AssertStartupFailsForPki(mismatched, validIdentityKey, clock);

        using var expired = InternalGrpcTestPkiBundle.Create(notBefore: DateTimeOffset.UtcNow.AddDays(-10), notAfter: DateTimeOffset.UtcNow.AddDays(-1));
        AssertStartupFailsForPki(expired, validIdentityKey, clock);

        using var notYetValid = InternalGrpcTestPkiBundle.Create(notBefore: DateTimeOffset.UtcNow.AddDays(2), notAfter: DateTimeOffset.UtcNow.AddDays(10));
        AssertStartupFailsForPki(notYetValid, validIdentityKey, clock);

        using var clientAuthOnly = InternalGrpcTestPkiBundle.Create(ekuOid: InternalGrpcTestPkiBundle.ClientAuthenticationOid);
        AssertStartupFailsForPki(clientAuthOnly, validIdentityKey, clock);

        using var missingEku = InternalGrpcTestPkiBundle.Create(includeEku: false);
        AssertStartupFailsForPki(missingEku, validIdentityKey, clock);

        using var caAsServer = InternalGrpcTestPkiBundle.Create(serverIsCa: true);
        AssertStartupFailsForPki(caAsServer, validIdentityKey, clock);

        using var missingSan = InternalGrpcTestPkiBundle.Create(includeSan: false);
        AssertStartupFailsForPki(missingSan, validIdentityKey, clock);

        // 3. Consumer configuration rejections: none, repeated keys, unknown consumer, weak/short/padded key, legacy fallback
        AssertStartupFails(new()
        {
            ["InternalGrpc:ServerCertificatePath"] = validPki.ServerCertificatePath,
            ["InternalGrpc:ServerPrivateKeyPath"] = validPki.ServerPrivateKeyPath
        });
        AssertStartupFails(new()
        {
            ["InternalGrpc:ServerCertificatePath"] = validPki.ServerCertificatePath,
            ["InternalGrpc:ServerPrivateKeyPath"] = validPki.ServerPrivateKeyPath,
            ["InternalGrpc:Consumers:Identity:ServiceKey"] = validIdentityKey,
            ["InternalGrpc:Consumers:Clinical:ServiceKey"] = validIdentityKey
        });
        AssertStartupFails(new()
        {
            ["InternalGrpc:ServerCertificatePath"] = validPki.ServerCertificatePath,
            ["InternalGrpc:ServerPrivateKeyPath"] = validPki.ServerPrivateKeyPath,
            ["InternalGrpc:Consumers:UnknownService:ServiceKey"] = validIdentityKey
        });
        AssertStartupFails(new()
        {
            ["InternalGrpc:ServerCertificatePath"] = validPki.ServerCertificatePath,
            ["InternalGrpc:ServerPrivateKeyPath"] = validPki.ServerPrivateKeyPath,
            ["InternalGrpc:Consumers:Identity:ServiceKey"] = "short-weak-key"
        });
        AssertStartupFails(new()
        {
            ["InternalGrpc:ServerCertificatePath"] = validPki.ServerCertificatePath,
            ["InternalGrpc:ServerPrivateKeyPath"] = validPki.ServerPrivateKeyPath,
            ["InternalGrpc:Consumers:Identity:ServiceKey"] = $" {validIdentityKey} "
        });
        AssertStartupFails(new()
        {
            ["InternalGrpc:ServerCertificatePath"] = validPki.ServerCertificatePath,
            ["InternalGrpc:ServerPrivateKeyPath"] = validPki.ServerPrivateKeyPath,
            ["InternalGrpc:Consumers:Identity:ServiceKey"] = validIdentityKey,
            ["InternalGrpc:Consumers:Clinical:ServiceKey"] = validClinicalKey,
            ["InternalGrpc:InternalServiceKey"] = InternalGrpcTestPkiBundle.GenerateCredential()
        });
    }

    [Fact]
    public async Task TlsAuthentication_RejectsInvalidMetadataBeforePersistence_AndRejectsUnenabledConsumer()
    {
        var ct = TestContext.Current.CancellationToken;
        var identityKey = InternalGrpcTestPkiBundle.GenerateCredential();
        var unenabledClinicalKey = InternalGrpcTestPkiBundle.GenerateCredential();
        var legacyGlobalKey = InternalGrpcTestPkiBundle.GenerateCredential();
        using var pki = InternalGrpcTestPkiBundle.Create();
        var (httpPort, grpcPort) = AllocateTwoDistinctPorts();

        // Broken DB connection proves authentication rejects BEFORE touching PostgreSQL (Unauthenticated, not Unavailable).
        const string brokenDb = "Host=127.0.0.1;Port=1;Database=unreachable;Username=u;Password=p;Timeout=1";
        var app = StartApiHost(
            brokenDb,
            httpPort,
            grpcPort,
            pki.ServerCertificatePath,
            pki.ServerPrivateKeyPath,
            identityKey,
            clinicalKey: null,
            new FixedTimeProvider(DateTimeOffset.UtcNow));
        await app.StartAsync(ct);

        try
        {
            using var channel = pki.CreateTrustedChannel(grpcPort);
            var invoker = channel.CreateCallInvoker();
            var request = new GetTenantAccessStateRequest { Slug = "clinica-cualquiera" };

            // Missing, empty, unknown, unenabled consumer, legacy key, duplicate same, duplicate different
            Metadata[] badHeaders =
            [
                [],
                [new(InternalGrpcOptions.HeaderName, string.Empty)],
                [new(InternalGrpcOptions.HeaderName, InternalGrpcTestPkiBundle.GenerateCredential())],
                [new(InternalGrpcOptions.HeaderName, unenabledClinicalKey)],
                [new(InternalGrpcOptions.HeaderName, legacyGlobalKey)],
                [new(InternalGrpcOptions.HeaderName, identityKey), new(InternalGrpcOptions.HeaderName, identityKey)],
                [new(InternalGrpcOptions.HeaderName, identityKey), new(InternalGrpcOptions.HeaderName, unenabledClinicalKey)]
            ];

            foreach (var headers in badHeaders)
            {
                var ex = await Assert.ThrowsAsync<RpcException>(() =>
                    invoker.AsyncUnaryCall(GetTenantAccessStateMethod, null, new CallOptions(headers, cancellationToken: ct), request).ResponseAsync);
                Assert.Equal(StatusCode.Unauthenticated, ex.StatusCode);
            }
        }
        finally
        {
            await app.StopAsync(ct);
            await app.DisposeAsync();
        }
    }

    private void AssertStartupFailsForPki(InternalGrpcTestPkiBundle pki, string identityKey, TimeProvider clock)
    {
        var opts = new InternalGrpcOptions
        {
            Enabled = true,
            Port = 8092,
            ServerCertificatePath = pki.ServerCertificatePath,
            ServerPrivateKeyPath = pki.ServerPrivateKeyPath,
            Consumers = { [InternalGrpcOptions.IdentityConsumerId] = new() { ServiceKey = identityKey } }
        };
        opts.ValidateWhenEnabled(8080);
        Assert.Throws<InvalidOperationException>(() => InternalGrpcServerCertificateLoader.Load(opts, clock));
    }

    private static void AssertStartupFails(Dictionary<string, string?> overrides)
    {
        var (httpPort, grpcPort) = AllocateTwoDistinctPorts();
        var args = new List<string>
        {
            "--ConnectionStrings:PlatformDatabase=Host=127.0.0.1;Port=5432;Database=unused;Username=unused",
            $"--Ports:Http={httpPort}",
            "--InternalGrpc:Enabled=true",
            $"--InternalGrpc:Port={grpcPort}"
        };
        foreach (var (k, v) in overrides)
        {
            args.Add($"--{k}={v}");
        }

        Assert.Throws<InvalidOperationException>(() => PlatformHostFactory.CreateApiApplication(args.ToArray()));
    }

    private static WebApplication StartApiHost(
        string dbConn,
        int httpPort,
        int grpcPort,
        string certPath,
        string keyPath,
        string identityKey,
        string? clinicalKey,
        TimeProvider timeProvider,
        IReadOnlyDictionary<string, string>? extraKeys = null)
    {
        var args = new List<string>
        {
            $"--ConnectionStrings:PlatformDatabase={dbConn}",
            $"--Ports:Http={httpPort}",
            "--InternalGrpc:Enabled=true",
            $"--InternalGrpc:Port={grpcPort}",
            $"--InternalGrpc:ServerCertificatePath={certPath}",
            $"--InternalGrpc:ServerPrivateKeyPath={keyPath}",
            $"--InternalGrpc:Consumers:Identity:ServiceKey={identityKey}"
        };
        if (extraKeys is not null)
        {
            args.AddRange(extraKeys.Select(entry => $"--InternalGrpc:Consumers:{entry.Key}:ServiceKey={entry.Value}"));
        }

        if (clinicalKey is not null)
        {
            args.Add($"--InternalGrpc:Consumers:Clinical:ServiceKey={clinicalKey}");
        }

        return PlatformHostFactory.CreateApiApplication(
            args.ToArray(),
            builder => builder.Services.Replace(ServiceDescriptor.Singleton(timeProvider)));
    }

    private static Task<GetTenantAccessStateResponse> CallAsync(
        CallInvoker invoker,
        GetTenantAccessStateRequest request,
        string serviceKey,
        CancellationToken ct)
    {
        var headers = new Metadata { { InternalGrpcOptions.HeaderName, serviceKey } };
        return invoker.AsyncUnaryCall(GetTenantAccessStateMethod, null, new CallOptions(headers, cancellationToken: ct), request).ResponseAsync;
    }

    private async Task<string> CreateMigratedDbAsync(string prefix, CancellationToken ct)
    {
        var dbConn = await fixture.CreateEmptyDatabaseAsync($"platint01_{prefix}_{Guid.NewGuid():N}", ct);
        await using var ctx = fixture.CreateDbContext(dbConn);
        await ctx.Database.MigrateAsync(ct);
        return dbConn;
    }

    private async Task<Api.Features.Tenants.GetTenantById.TenantDetails> SeedTenantAsync(
        string dbConn,
        string slug,
        string name,
        int maxAccounts,
        DomainState state,
        bool assignValidPlan,
        TimeProvider clock,
        CancellationToken ct)
    {
        await using var ctx = fixture.CreateDbContext(dbConn);
        var handler = new RegisterTenantHandler(ctx, clock, NullLogger<RegisterTenantHandler>.Instance);
        var created = await handler.HandleAsync(
            new RegisterTenantCommand(slug, name, $"c@{slug}.test", "Admin", $"a@{slug}.test", maxAccounts),
            ct);
        Assert.Equal(RegisterTenantStatus.Created, created.Status);

        await using var conn = new NpgsqlConnection(dbConn);
        await conn.OpenAsync(ct);
        await using (var cmd = new NpgsqlCommand("UPDATE platform.tenants SET operational_state = @state WHERE id = @id;", conn))
        {
            cmd.Parameters.AddWithValue("state", state.ToCode());
            cmd.Parameters.AddWithValue("id", created.Tenant!.Id);
            await cmd.ExecuteNonQueryAsync(ct);
        }

        if (assignValidPlan)
        {
            var planId = Guid.NewGuid();
            var today = TenantCommercialValidityEvaluator.GetGmtMinus6Date(clock.GetUtcNow());
            await using var planCmd = new NpgsqlCommand(
                """
                INSERT INTO platform.plans (id, code, name, max_active_accounts, created_at_utc)
                VALUES (@planId, @code, 'Plan INT01', @max, @now);
                UPDATE platform.tenants SET plan_id = @planId, valid_from = @vf, valid_until = @vu WHERE id = @tid;
                """,
                conn);
            planCmd.Parameters.AddWithValue("planId", planId);
            planCmd.Parameters.AddWithValue("code", $"plan-{planId:N}"[..20]);
            planCmd.Parameters.AddWithValue("max", maxAccounts);
            planCmd.Parameters.AddWithValue("now", clock.GetUtcNow());
            planCmd.Parameters.AddWithValue("vf", today.AddDays(-1));
            planCmd.Parameters.AddWithValue("vu", today.AddDays(30));
            planCmd.Parameters.AddWithValue("tid", created.Tenant.Id);
            await planCmd.ExecuteNonQueryAsync(ct);
        }

        return created.Tenant;
    }

    private static (int HttpPort, int GrpcPort) AllocateTwoDistinctPorts()
    {
        using var l1 = new TcpListener(IPAddress.Loopback, 0);
        using var l2 = new TcpListener(IPAddress.Loopback, 0);
        l1.Start();
        l2.Start();
        return (((IPEndPoint)l1.LocalEndpoint).Port, ((IPEndPoint)l2.LocalEndpoint).Port);
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
