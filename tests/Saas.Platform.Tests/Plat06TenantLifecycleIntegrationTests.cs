using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Saas.Contracts.PlatformIdentity.V1;
using Saas.Platform.Api;
using Saas.Platform.Api.Domain;
using Saas.Platform.Api.Features.Provisioning;
using Saas.Platform.Api.Features.Tenants.AdminHttp;
using Saas.Platform.Api.Features.Tenants.GetTenantAccessState;
using Saas.Platform.Api.Features.Tenants.RegisterTenant;
using Xunit;
using static Saas.Platform.Tests.AdminApiSecurityTests;
using DomainOperationalState = Saas.Platform.Api.Domain.TenantOperationalState;
using ProtoOperationalState = Saas.Contracts.PlatformIdentity.V1.TenantOperationalState;

namespace Saas.Platform.Tests;

public sealed class Plat06TenantLifecycleIntegrationTests(PostgreSqlFixture fixture)
    : IClassFixture<PostgreSqlFixture>, IDisposable
{
    private static readonly string InternalGrpcKey = InternalGrpcTestPkiBundle.GenerateCredential();

    private static readonly Method<GetTenantAccessStateRequest, GetTenantAccessStateResponse> GetTenantAccessStateMethod =
        new(
            MethodType.Unary,
            "vital.platform_identity.v1.TenantAccessService",
            "GetTenantAccessState",
            Marshallers.Create(r => r.ToByteArray(), GetTenantAccessStateRequest.Parser.ParseFrom),
            Marshallers.Create(r => r.ToByteArray(), GetTenantAccessStateResponse.Parser.ParseFrom));

    private readonly TestJwtTokenFactory _tokens = new();

    public void Dispose() => _tokens.Dispose();

    [Fact]
    public async Task PatchTenantAdminData_UpdatesPersistedFields_PreservesProvisioningAndRejectsInvalidPayloads()
    {
        var ct = TestContext.Current.CancellationToken;
        var dbConn = await CreateMigratedDbAsync("patch", ct);
        var subjectId = Guid.NewGuid();
        var jwt = _tokens.CreateSuperAdminToken(subjectId: subjectId);
        var identityStub = CreateActiveSuperAdminStub(subjectId);

        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 11, 29, 18, 0, 0, TimeSpan.Zero));
        var seeded = await SeedTenantWithCompletedProvisioningAsync(dbConn, "clinica-p06-upd", clock, maxAccounts: 12, makeActive: true, ct);

        await using var host = await StartLifecycleHostAsync(dbConn, identityStub, ct);

        // 1. Consulta inicial entrega X-Tenant-Version coincidente con ConcurrencyStamp (sin ETag ni concurrencyStamp JSON)
        using var getInitial = await SendGetAsync(host.HttpClient, $"/v1/tenants/{seeded.TenantId:D}", jwt, ct);
        Assert.Equal(HttpStatusCode.OK, getInitial.StatusCode);
        Assert.False(getInitial.Headers.Contains("ETag"));
        var initialVersion = GetTenantVersionHeader(getInitial);
        var getInitialBody = await getInitial.Content.ReadAsStringAsync(ct);
        Assert.DoesNotContain("concurrencyStamp", getInitialBody, StringComparison.OrdinalIgnoreCase);

        // 2. PATCH parcial (solo name), omitiendo contactEmail
        using var patchName = await SendJsonAsync(
            host.HttpClient,
            HttpMethod.Patch,
            $"/v1/tenants/{seeded.TenantId:D}",
            """{"name":"  Clínica Vida Renovada  "}""",
            jwt,
            ct,
            expectedVersion: initialVersion);

        Assert.Equal(HttpStatusCode.OK, patchName.StatusCode);
        Assert.False(patchName.Headers.Contains("ETag"));
        var updatedVersion = GetTenantVersionHeader(patchName);
        Assert.NotEqual(initialVersion, updatedVersion);

        var bodyAfterName = await patchName.Content.ReadAsStringAsync(ct);
        using var docName = JsonDocument.Parse(bodyAfterName);
        Assert.Equal("Clínica Vida Renovada", docName.RootElement.GetProperty("name").GetString());
        Assert.Equal("contacto@clinica-p06-upd.test", docName.RootElement.GetProperty("contactEmail").GetString());
        Assert.Equal("clinica-p06-upd", docName.RootElement.GetProperty("publicId").GetString());
        Assert.Equal("ACTIVA", docName.RootElement.GetProperty("operationalState").GetString());
        Assert.True(docName.RootElement.GetProperty("mayAuthenticate").GetBoolean());

        // 3. PATCH parcial (solo contactEmail) + reflejo en gRPC GetTenantAccessState
        using var patchEmail = await SendJsonAsync(
            host.HttpClient,
            HttpMethod.Patch,
            $"/v1/tenants/{seeded.TenantId:D}",
            """{"contactEmail":"  GERENCIA@Vida-Renovada.Test  "}""",
            jwt,
            ct,
            expectedVersion: updatedVersion);
        Assert.Equal(HttpStatusCode.OK, patchEmail.StatusCode);

        var versionAfterEmail = GetTenantVersionHeader(patchEmail);
        Assert.NotEqual(updatedVersion, versionAfterEmail);

        // 4. Repetición sin cambios efectivos no rota X-Tenant-Version ni UpdatedAtUtc
        var bodyAfterEmail = await patchEmail.Content.ReadAsStringAsync(ct);
        using var docEmail = JsonDocument.Parse(bodyAfterEmail);
        var updatedAtBeforeNoOp = docEmail.RootElement.GetProperty("updatedAtUtc").GetString();

        using var noOpPatch = await SendJsonAsync(
            host.HttpClient,
            HttpMethod.Patch,
            $"/v1/tenants/{seeded.TenantId:D}",
            """{"name":"Clínica Vida Renovada","contactEmail":"gerencia@vida-renovada.test"}""",
            jwt,
            ct,
            expectedVersion: versionAfterEmail);
        Assert.Equal(HttpStatusCode.OK, noOpPatch.StatusCode);
        Assert.Equal(versionAfterEmail, GetTenantVersionHeader(noOpPatch));
        using var noOpDoc = JsonDocument.Parse(await noOpPatch.Content.ReadAsStringAsync(ct));
        Assert.Equal(updatedAtBeforeNoOp, noOpDoc.RootElement.GetProperty("updatedAtUtc").GetString());

        // 5. gRPC refleja nuevo nombre sin alterar datos de aprovisionamiento ni key evidence en PostgreSQL
        var grpcState = await host.CallGrpcAsync(new GetTenantAccessStateRequest { TenantId = seeded.TenantId.ToString("D") }, ct);
        Assert.Equal("Clínica Vida Renovada", grpcState.Name);
        Assert.Equal(ProtoOperationalState.Activa, grpcState.State);
        Assert.True(grpcState.MayAuthenticate);

        await AssertProvisioningHistoryUntouchedAsync(dbConn, seeded, ct);

        // 6. Rechazos estrictos 400: null explícito, objeto vacío, campo no permitido, duplicado, email inválido
        foreach (var badPayload in new[]
        {
            "{}",
            """{"name":null}""",
            """{"contactEmail":null}""",
            """{"publicId":"otro-slug","name":"Clínica"}""",
            """{"name":"A","contactEmail":"correo-malo"}""",
            """{"name":"Clínica Uno","name":"Clínica Dos"}"""
        })
        {
            using var badResp = await SendJsonAsync(
                host.HttpClient,
                HttpMethod.Patch,
                $"/v1/tenants/{seeded.TenantId:D}",
                badPayload,
                jwt,
                ct,
                expectedVersion: versionAfterEmail);
            Assert.Equal(HttpStatusCode.BadRequest, badResp.StatusCode);
        }
    }

    [Fact]
    public async Task PutQuota_AllowsIncreaseAndNullInit_RejectsReduction422_AndUpdatesHttpAndGrpc()
    {
        var ct = TestContext.Current.CancellationToken;
        var dbConn = await CreateMigratedDbAsync("quota", ct);
        var subjectId = Guid.NewGuid();
        var jwt = _tokens.CreateSuperAdminToken(subjectId: subjectId);
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 11, 29, 18, 15, 0, TimeSpan.Zero));

        var active = await SeedTenantWithCompletedProvisioningAsync(dbConn, "clinica-quota-act", clock, maxAccounts: 10, makeActive: true, ct);
        var legacyNullQuotaId = await SeedLegacyTenantWithNullQuotaAsync(dbConn, "clinica-quota-leg", clock, ct);

        await using var host = await StartLifecycleHostAsync(dbConn, CreateActiveSuperAdminStub(subjectId), ct);

        using var getActive = await SendGetAsync(host.HttpClient, $"/v1/tenants/{active.TenantId:D}", jwt, ct);
        var activeVersion = GetTenantVersionHeader(getActive);
        using var getLegacy = await SendGetAsync(host.HttpClient, $"/v1/tenants/{legacyNullQuotaId:D}", jwt, ct);
        var legacyVersion = GetTenantVersionHeader(getLegacy);

        // 1. Aumento válido -> 200 y reflejado en GET + gRPC
        using var incResp = await SendJsonAsync(
            host.HttpClient,
            HttpMethod.Put,
            $"/v1/tenants/{active.TenantId:D}/quota",
            """{"maxActiveAccounts":35}""",
            jwt,
            ct,
            expectedVersion: activeVersion);
        Assert.Equal(HttpStatusCode.OK, incResp.StatusCode);
        var incVersion = GetTenantVersionHeader(incResp);
        Assert.NotEqual(activeVersion, incVersion);
        using var incDoc = JsonDocument.Parse(await incResp.Content.ReadAsStringAsync(ct));
        Assert.Equal(35, incDoc.RootElement.GetProperty("maxActiveAccounts").GetInt32());

        var grpcState = await host.CallGrpcAsync(new GetTenantAccessStateRequest { TenantId = active.TenantId.ToString("D") }, ct);
        Assert.Equal(35, grpcState.MaxActiveAccounts);

        // 2. Mismo valor -> 200 sin cambios ni rotación de X-Tenant-Version
        using var sameResp = await SendJsonAsync(
            host.HttpClient,
            HttpMethod.Put,
            $"/v1/tenants/{active.TenantId:D}/quota",
            """{"maxActiveAccounts":35}""",
            jwt,
            ct,
            expectedVersion: incVersion);
        Assert.Equal(HttpStatusCode.OK, sameResp.StatusCode);
        Assert.Equal(incVersion, GetTenantVersionHeader(sameResp));

        // 3. Reducción rechazada con 422 QUOTA_REDUCTION_NOT_SUPPORTED
        using var reduceResp = await SendJsonAsync(
            host.HttpClient,
            HttpMethod.Put,
            $"/v1/tenants/{active.TenantId:D}/quota",
            """{"maxActiveAccounts":20}""",
            jwt,
            ct,
            expectedVersion: incVersion);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, reduceResp.StatusCode);
        using var reduceDoc = JsonDocument.Parse(await reduceResp.Content.ReadAsStringAsync(ct));
        Assert.Equal("QUOTA_REDUCTION_NOT_SUPPORTED", reduceDoc.RootElement.GetProperty("code").GetString());

        // 4. Cuota cero / negativa / nula -> 400
        foreach (var badQuota in new[] { """{"maxActiveAccounts":0}""", """{"maxActiveAccounts":-5}""", """{"maxActiveAccounts":null}""" })
        {
            using var badResp = await SendJsonAsync(
                host.HttpClient,
                HttpMethod.Put,
                $"/v1/tenants/{active.TenantId:D}/quota",
                badQuota,
                jwt,
                ct,
                expectedVersion: incVersion);
            Assert.Equal(HttpStatusCode.BadRequest, badResp.StatusCode);
        }

        // 5. Establecer cuota cuando estaba null en registro legado -> 200
        using var legacyResp = await SendJsonAsync(
            host.HttpClient,
            HttpMethod.Put,
            $"/v1/tenants/{legacyNullQuotaId:D}/quota",
            """{"maxActiveAccounts":8}""",
            jwt,
            ct,
            expectedVersion: legacyVersion);
        Assert.Equal(HttpStatusCode.OK, legacyResp.StatusCode);
        using var legacyDoc = JsonDocument.Parse(await legacyResp.Content.ReadAsStringAsync(ct));
        Assert.Equal(8, legacyDoc.RootElement.GetProperty("maxActiveAccounts").GetInt32());
    }

    [Fact]
    public async Task SuspendAndReactivate_TransitionStatesAtomically_ReflectInGrpc_PreserveProvisioning_AndRejectIncompatibleStates()
    {
        var ct = TestContext.Current.CancellationToken;
        var dbConn = await CreateMigratedDbAsync("lifecycle", ct);
        var subjectId = Guid.NewGuid();
        var jwt = _tokens.CreateSuperAdminToken(subjectId: subjectId);
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 11, 29, 18, 30, 0, TimeSpan.Zero));

        var active = await SeedTenantWithCompletedProvisioningAsync(dbConn, "clinica-life-act", clock, maxAccounts: 20, makeActive: true, ct);
        var pending = await SeedTenantWithCompletedProvisioningAsync(dbConn, "clinica-life-pend", clock, maxAccounts: 10, makeActive: false, ct);

        await using var host = await StartLifecycleHostAsync(dbConn, CreateActiveSuperAdminStub(subjectId), ct);

        using var getActive = await SendGetAsync(host.HttpClient, $"/v1/tenants/{active.TenantId:D}", jwt, ct);
        var activeVersion = GetTenantVersionHeader(getActive);
        using var getPending = await SendGetAsync(host.HttpClient, $"/v1/tenants/{pending.TenantId:D}", jwt, ct);
        var pendingVersion = GetTenantVersionHeader(getPending);

        // 1. Suspender o reactivar PENDIENTE_ADMIN rechazado con 409 (sin omitir aprovisionamiento)
        using var pendSuspend = await SendEmptyPostAsync(host.HttpClient, $"/v1/tenants/{pending.TenantId:D}/suspend", jwt, ct, expectedVersion: pendingVersion);
        Assert.Equal(HttpStatusCode.Conflict, pendSuspend.StatusCode);

        using var pendReactivate = await SendEmptyPostAsync(host.HttpClient, $"/v1/tenants/{pending.TenantId:D}/reactivate", jwt, ct, expectedVersion: pendingVersion);
        Assert.Equal(HttpStatusCode.Conflict, pendReactivate.StatusCode);

        // 2. ACTIVA -> SUSPENDIDA
        using var suspendResp = await SendEmptyPostAsync(host.HttpClient, $"/v1/tenants/{active.TenantId:D}/suspend", jwt, ct, expectedVersion: activeVersion);
        Assert.Equal(HttpStatusCode.OK, suspendResp.StatusCode);
        var suspendedVersion = GetTenantVersionHeader(suspendResp);
        Assert.NotEqual(activeVersion, suspendedVersion);
        using var suspendDoc = JsonDocument.Parse(await suspendResp.Content.ReadAsStringAsync(ct));
        Assert.Equal("SUSPENDIDA", suspendDoc.RootElement.GetProperty("operationalState").GetString());
        Assert.False(suspendDoc.RootElement.GetProperty("mayAuthenticate").GetBoolean());
        var suspendedUpdatedAt = suspendDoc.RootElement.GetProperty("updatedAtUtc").GetString();

        // Idempotente sobre SUSPENDIDA sin mutar timestamps ni X-Tenant-Version
        using var repeatSuspend = await SendEmptyPostAsync(host.HttpClient, $"/v1/tenants/{active.TenantId:D}/suspend", jwt, ct, expectedVersion: suspendedVersion);
        Assert.Equal(HttpStatusCode.OK, repeatSuspend.StatusCode);
        Assert.Equal(suspendedVersion, GetTenantVersionHeader(repeatSuspend));
        using var repeatSuspendDoc = JsonDocument.Parse(await repeatSuspend.Content.ReadAsStringAsync(ct));
        Assert.Equal(suspendedUpdatedAt, repeatSuspendDoc.RootElement.GetProperty("updatedAtUtc").GetString());

        // gRPC informa SUSPENDIDA y MayAuthenticate = false; listado informa SUSPENDIDA
        var grpcSuspended = await host.CallGrpcAsync(new GetTenantAccessStateRequest { TenantId = active.TenantId.ToString("D") }, ct);
        Assert.Equal(ProtoOperationalState.Suspendida, grpcSuspended.State);
        Assert.False(grpcSuspended.MayAuthenticate);

        using var listSuspended = await SendGetAsync(host.HttpClient, "/v1/tenants?page=1&pageSize=20", jwt, ct);
        Assert.Equal(HttpStatusCode.OK, listSuspended.StatusCode);
        using var listSuspendedDoc = JsonDocument.Parse(await listSuspended.Content.ReadAsStringAsync(ct));
        var activeItemInList = listSuspendedDoc.RootElement.GetProperty("items").EnumerateArray()
            .Single(x => x.GetProperty("id").GetString() == active.TenantId.ToString("D"));
        Assert.Equal("SUSPENDIDA", activeItemInList.GetProperty("operationalState").GetString());
        Assert.False(activeItemInList.GetProperty("mayAuthenticate").GetBoolean());

        // 3. SUSPENDIDA -> ACTIVA via POST /reactivate
        using var blocked = await SendEmptyPostAsync(host.HttpClient, $"/v1/tenants/{active.TenantId:D}/reactivate", jwt, ct, expectedVersion: suspendedVersion);
        Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
        await AssertProvisioningHistoryUntouchedAsync(dbConn, active, ct);

        await using (var evidenceConnection = new NpgsqlConnection(dbConn))
        {
            await evidenceConnection.OpenAsync(ct);
            await using var insert = new NpgsqlCommand("""
                INSERT INTO platform.service_database_preparation_evidence (operation_id, revision, confirmed_at_utc)
                VALUES (@operation, 'six-services-v1', now())
                """, evidenceConnection);
            insert.Parameters.AddWithValue("operation", active.OperationId);
            await insert.ExecuteNonQueryAsync(ct);
        }

        using var reactivateResp = await SendEmptyPostAsync(host.HttpClient, $"/v1/tenants/{active.TenantId:D}/reactivate", jwt, ct, expectedVersion: suspendedVersion);
        Assert.Equal(HttpStatusCode.OK, reactivateResp.StatusCode);
        var reactivatedVersion = GetTenantVersionHeader(reactivateResp);
        Assert.NotEqual(suspendedVersion, reactivatedVersion);
        using var reactDoc = JsonDocument.Parse(await reactivateResp.Content.ReadAsStringAsync(ct));
        Assert.Equal("ACTIVA", reactDoc.RootElement.GetProperty("operationalState").GetString());
        Assert.True(reactDoc.RootElement.GetProperty("mayAuthenticate").GetBoolean());

        // Idempotente sobre ACTIVA sin rotar X-Tenant-Version
        using var repeatReactivate = await SendEmptyPostAsync(host.HttpClient, $"/v1/tenants/{active.TenantId:D}/reactivate", jwt, ct, expectedVersion: reactivatedVersion);
        Assert.Equal(HttpStatusCode.OK, repeatReactivate.StatusCode);
        Assert.Equal(reactivatedVersion, GetTenantVersionHeader(repeatReactivate));

        var grpcActive = await host.CallGrpcAsync(new GetTenantAccessStateRequest { Slug = "clinica-life-act" }, ct);
        Assert.Equal(ProtoOperationalState.Activa, grpcActive.State);
        Assert.True(grpcActive.MayAuthenticate);

        // 4. Operación histórica y CompletedAtUtc intactas, cero operaciones nuevas
        await AssertProvisioningHistoryUntouchedAsync(dbConn, active, ct);

        // 5. Clínica SUSPENDIDA sin aprovisionamiento COMPLETED (corrupta/incompleta) no puede reactivarse -> 409
        var legacySuspendedId = await SeedLegacyTenantWithNullQuotaAsync(dbConn, "clinica-sus-no-op", clock, ct);
        await using (var conn = new NpgsqlConnection(dbConn))
        {
            await conn.OpenAsync(ct);
            await using var cmd = new NpgsqlCommand("UPDATE platform.tenants SET operational_state = 'SUSPENDIDA', max_active_accounts = 10 WHERE id = @id;", conn);
            cmd.Parameters.AddWithValue("id", legacySuspendedId);
            Assert.Equal(1, await cmd.ExecuteNonQueryAsync(ct));
        }

        using var getLegacySuspended = await SendGetAsync(host.HttpClient, $"/v1/tenants/{legacySuspendedId:D}", jwt, ct);
        var legacySuspendedVersion = GetTenantVersionHeader(getLegacySuspended);
        using var corruptReactivate = await SendEmptyPostAsync(host.HttpClient, $"/v1/tenants/{legacySuspendedId:D}/reactivate", jwt, ct, expectedVersion: legacySuspendedVersion);
        Assert.Equal(HttpStatusCode.Conflict, corruptReactivate.StatusCode);
        using var corruptDoc = JsonDocument.Parse(await corruptReactivate.Content.ReadAsStringAsync(ct));
        Assert.Equal("TENANT_REACTIVATION_PREREQUISITE_UNMET", corruptDoc.RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public async Task AuthAndIdentityFailClosed_EnforcesSuperAdminAndIdentityVerificationAcrossAllLifecycleRoutes()
    {
        var ct = TestContext.Current.CancellationToken;
        var dbConn = await CreateMigratedDbAsync("auth", ct);
        var subjectId = Guid.NewGuid();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 11, 29, 19, 0, 0, TimeSpan.Zero));
        var seeded = await SeedTenantWithCompletedProvisioningAsync(dbConn, "clinica-p06-auth", clock, maxAccounts: 15, makeActive: true, ct);

        var nextIdentityStatus = HttpStatusCode.OK;
        var identityBody = $$"""{"id":"{{subjectId:D}}","tenantId":null,"active":true,"mustChangePassword":false,"role":"SUPER_ADMIN"}""";
        var throwTransport = false;

        var identityHandler = new StubIdentityHttpHandler(_ =>
        {
            if (throwTransport)
            {
                throw new HttpRequestException("Simulated Identity outage.");
            }

            return new HttpResponseMessage(nextIdentityStatus)
            {
                Content = new StringContent(identityBody, Encoding.UTF8, "application/json")
            };
        });

        await using var host = await StartLifecycleHostAsync(dbConn, identityHandler, ct);

        var endpoints = new (HttpMethod Method, string Path, string? Body)[]
        {
            (HttpMethod.Patch, $"/v1/tenants/{seeded.TenantId:D}", """{"name":"No Autorizado"}"""),
            (HttpMethod.Put, $"/v1/tenants/{seeded.TenantId:D}/quota", """{"maxActiveAccounts":50}"""),
            (HttpMethod.Post, $"/v1/tenants/{seeded.TenantId:D}/suspend", null),
            (HttpMethod.Post, $"/v1/tenants/{seeded.TenantId:D}/reactivate", null)
        };

        var clinicAdminJwt = _tokens.CreateClinicUserToken("ADMIN_CLINICA", seeded.TenantId);
        var specialistJwt = _tokens.CreateClinicUserToken("ESPECIALISTA", seeded.TenantId);
        var auxiliaryJwt = _tokens.CreateClinicUserToken("AUXILIAR", seeded.TenantId);
        var superAdminJwt = _tokens.CreateSuperAdminToken(subjectId: subjectId);

        foreach (var (method, path, body) in endpoints)
        {
            // Anónimo -> 401
            using var anonReq = CreateHttpRequest(method, path, body, bearer: null);
            Assert.Equal(HttpStatusCode.Unauthorized, (await host.HttpClient.SendAsync(anonReq, ct)).StatusCode);

            // JWT inválido -> 401
            using var badJwtReq = CreateHttpRequest(method, path, body, bearer: "invalid.jwt.value");
            Assert.Equal(HttpStatusCode.Unauthorized, (await host.HttpClient.SendAsync(badJwtReq, ct)).StatusCode);

            // Roles clínicos reconocidos (incl. auxiliar Secretaría/Enfermería) -> 403
            foreach (var roleJwt in new[] { clinicAdminJwt, specialistJwt, auxiliaryJwt })
            {
                using var roleReq = CreateHttpRequest(method, path, body, roleJwt);
                Assert.Equal(HttpStatusCode.Forbidden, (await host.HttpClient.SendAsync(roleReq, ct)).StatusCode);
            }
        }

        // SuperAdmin inactivo en Identity -> 403 sin mutar DB
        nextIdentityStatus = HttpStatusCode.OK;
        identityBody = $$"""{"id":"{{subjectId:D}}","tenantId":null,"active":false,"mustChangePassword":false,"role":"SUPER_ADMIN"}""";
        var someVersion = Guid.NewGuid().ToString("D");
        using var inactiveSuspend = await SendEmptyPostAsync(host.HttpClient, $"/v1/tenants/{seeded.TenantId:D}/suspend", superAdminJwt, ct, expectedVersion: someVersion);
        Assert.Equal(HttpStatusCode.Forbidden, inactiveSuspend.StatusCode);

        // Identity inaccesible -> 503 fail-closed sin mutar DB
        throwTransport = true;
        using var outageQuota = await SendJsonAsync(host.HttpClient, HttpMethod.Put, $"/v1/tenants/{seeded.TenantId:D}/quota", """{"maxActiveAccounts":99}""", superAdminJwt, ct, expectedVersion: someVersion);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, outageQuota.StatusCode);

        // DB intacta tras todos los rechazos
        await using var verifyDb = fixture.CreateDbContext(dbConn);
        var unchanged = await verifyDb.Tenants.AsNoTracking().SingleAsync(t => t.Id == seeded.TenantId, ct);
        Assert.Equal(DomainOperationalState.Activa, unchanged.OperationalState);
        Assert.Equal(15, unchanged.MaxActiveAccounts);
        Assert.False(verifyDb.Database.HasPendingModelChanges());
    }

    [Fact]
    public async Task TenantVersionConcurrency_EnforcesRequiredHeader_RejectsMissingInvalidAndStale_AndPreservesInitialActivation()
    {
        var ct = TestContext.Current.CancellationToken;
        var dbConn = await CreateMigratedDbAsync("concurrency", ct);
        var subjectId = Guid.NewGuid();
        var jwt = _tokens.CreateSuperAdminToken(subjectId: subjectId);
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 11, 29, 19, 30, 0, TimeSpan.Zero));
        var active = await SeedTenantWithCompletedProvisioningAsync(dbConn, "clinica-conc", clock, maxAccounts: 10, makeActive: true, ct);

        await using var host = await StartLifecycleHostAsync(dbConn, CreateActiveSuperAdminStub(subjectId), ct);

        // 0. Alta administrativa (POST /v1/tenants) NO exige X-Expected-Tenant-Version y sí emite X-Tenant-Version
        using var registerResp = await SendJsonAsync(
            host.HttpClient,
            HttpMethod.Post,
            "/v1/tenants",
            """
            {
              "publicId": "clinica-post-sin-version",
              "name": "Clínica Sin Versión Previa",
              "contactEmail": "contacto@clinica-post-sin-version.test",
              "initialAdminFullName": "Dra. Admin Nueva",
              "initialAdminEmail": "admin@clinica-post-sin-version.test",
              "maxActiveAccounts": 12
            }
            """,
            jwt,
            ct);
        Assert.Equal(HttpStatusCode.Created, registerResp.StatusCode);
        Assert.False(registerResp.Headers.Contains("ETag"));
        var registeredVersion = GetTenantVersionHeader(registerResp);
        Assert.True(Guid.TryParseExact(registeredVersion, "D", out _));

        // 1. Todas las cuatro mutaciones sin X-Expected-Tenant-Version -> 400 MISSING_TENANT_VERSION sin tocar PostgreSQL
        foreach (var (method, path, body) in new (HttpMethod, string, string?)[]
        {
            (HttpMethod.Patch, $"/v1/tenants/{active.TenantId:D}", """{"name":"Sin Version"}"""),
            (HttpMethod.Put, $"/v1/tenants/{active.TenantId:D}/quota", """{"maxActiveAccounts":25}"""),
            (HttpMethod.Post, $"/v1/tenants/{active.TenantId:D}/suspend", null),
            (HttpMethod.Post, $"/v1/tenants/{active.TenantId:D}/reactivate", null)
        })
        {
            using var missingResp = method == HttpMethod.Post && body is null
                ? await SendEmptyPostAsync(host.HttpClient, path, jwt, ct)
                : await SendJsonAsync(host.HttpClient, method, path, body!, jwt, ct);

            Assert.Equal(HttpStatusCode.BadRequest, missingResp.StatusCode);
            using var missingDoc = JsonDocument.Parse(await missingResp.Content.ReadAsStringAsync(ct));
            Assert.Equal("MISSING_TENANT_VERSION", missingDoc.RootElement.GetProperty("code").GetString());
        }

        // 2. Token malformado / vacío / entre comillas -> 400 INVALID_TENANT_VERSION sin modificar PostgreSQL
        using var initialGet = await SendGetAsync(host.HttpClient, $"/v1/tenants/{active.TenantId:D}", jwt, ct);
        var staleVersion = GetTenantVersionHeader(initialGet);

        foreach (var badVersion in new[] { "not-a-uuid", $"\"{staleVersion}\"", Guid.Empty.ToString("D") })
        {
            using var badVersionResp = await SendEmptyPostAsync(
                host.HttpClient,
                $"/v1/tenants/{active.TenantId:D}/suspend",
                jwt,
                ct,
                expectedVersion: badVersion);
            Assert.Equal(HttpStatusCode.BadRequest, badVersionResp.StatusCode);
            using var badDoc = JsonDocument.Parse(await badVersionResp.Content.ReadAsStringAsync(ct));
            Assert.Equal("INVALID_TENANT_VERSION", badDoc.RootElement.GetProperty("code").GetString());
        }

        // 3. Suspensión válida rota ConcurrencyStamp / X-Tenant-Version
        using var suspendOk = await SendEmptyPostAsync(host.HttpClient, $"/v1/tenants/{active.TenantId:D}/suspend", jwt, ct, expectedVersion: staleVersion);
        Assert.Equal(HttpStatusCode.OK, suspendOk.StatusCode);
        var afterSuspendVersion = GetTenantVersionHeader(suspendOk);
        Assert.NotEqual(staleVersion, afterSuspendVersion);

        // 4. Modificación de cuota, datos o reactivación con versión previa -> 409 CONCURRENCY_CONFLICT sin sobrescribir
        using var staleQuota = await SendJsonAsync(host.HttpClient, HttpMethod.Put, $"/v1/tenants/{active.TenantId:D}/quota", """{"maxActiveAccounts":40}""", jwt, ct, expectedVersion: staleVersion);
        Assert.Equal(HttpStatusCode.Conflict, staleQuota.StatusCode);
        using var staleQuotaDoc = JsonDocument.Parse(await staleQuota.Content.ReadAsStringAsync(ct));
        Assert.Equal("CONCURRENCY_CONFLICT", staleQuotaDoc.RootElement.GetProperty("code").GetString());

        using var stalePatch = await SendJsonAsync(host.HttpClient, HttpMethod.Patch, $"/v1/tenants/{active.TenantId:D}", """{"name":"No Sobrescribir"}""", jwt, ct, expectedVersion: staleVersion);
        Assert.Equal(HttpStatusCode.Conflict, stalePatch.StatusCode);

        // 5. Interacción con activación inicial PLAT-05D: un PATCH mientras está PENDIENTE_ADMIN rota concurrency_stamp antes de activar,
        //    pero la activación atómica posterior en Worker sigue completando sobre PENDIENTE_ADMIN sin perder los nuevos datos.
        var pending = await SeedTenantWithCompletedProvisioningAsync(dbConn, "clinica-p05d-p06", clock, maxAccounts: 10, makeActive: false, ct);
        using var getPending = await SendGetAsync(host.HttpClient, $"/v1/tenants/{pending.TenantId:D}", jwt, ct);
        var pendingVersion = GetTenantVersionHeader(getPending);

        using var patchPending = await SendJsonAsync(
            host.HttpClient,
            HttpMethod.Patch,
            $"/v1/tenants/{pending.TenantId:D}",
            """{"name":"Clínica Actualizada Antes De Activar"}""",
            jwt,
            ct,
            expectedVersion: pendingVersion);
        Assert.Equal(HttpStatusCode.OK, patchPending.StatusCode);
        var versionBeforeActivation = GetTenantVersionHeader(patchPending);

        // Worker activa con PLAT-05D sobre PostgreSQL real
        await using (var workerDb = fixture.CreateDbContext(dbConn))
        {
            var leaseStore = new ProvisioningLeaseStore(workerDb);
            var acquired = await leaseStore.TryAcquireNextAsync("worker-p05d", clock.GetUtcNow(), TimeSpan.FromMinutes(2), 4, ct);
            Assert.NotNull(acquired);
            var actRes = await leaseStore.TryCompleteAndActivateTenantAsync(acquired.Token, pending.TenantId, clock, true, true, ct);
            Assert.Equal(TenantActivationStatus.Activated, actRes.Status);
        }

        // Una versión anterior a la activación PLAT-05D ya es obsoleta y rechazado con 409
        using var postActivationStaleSuspend = await SendEmptyPostAsync(
            host.HttpClient,
            $"/v1/tenants/{pending.TenantId:D}/suspend",
            jwt,
            ct,
            expectedVersion: versionBeforeActivation);
        Assert.Equal(HttpStatusCode.Conflict, postActivationStaleSuspend.StatusCode);

        await using var checkDb = fixture.CreateDbContext(dbConn);
        var finalTenant = await checkDb.Tenants.AsNoTracking().SingleAsync(t => t.Id == pending.TenantId, ct);
        Assert.Equal(DomainOperationalState.Activa, finalTenant.OperationalState);
        Assert.Equal("Clínica Actualizada Antes De Activar", finalTenant.Name);
        Assert.Equal(10, (await checkDb.Tenants.AsNoTracking().SingleAsync(t => t.Id == active.TenantId, ct)).MaxActiveAccounts);
    }

    [Fact]
    public async Task OptimisticConcurrency_TwoEfCoreContextsLoadingSameTenant_AllowsFirstWriteAndRejectsSecond()
    {
        var ct = TestContext.Current.CancellationToken;
        var dbConn = await CreateMigratedDbAsync("ef_race", ct);
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 11, 29, 20, 0, 0, TimeSpan.Zero));
        var seeded = await SeedTenantWithCompletedProvisioningAsync(dbConn, "clinica-ef-race", clock, maxAccounts: 10, makeActive: true, ct);

        await using var ctxOne = fixture.CreateDbContext(dbConn);
        await using var ctxTwo = fixture.CreateDbContext(dbConn);

        var tenantOne = await ctxOne.Tenants.SingleAsync(t => t.Id == seeded.TenantId, ct);
        var tenantTwo = await ctxTwo.Tenants.SingleAsync(t => t.Id == seeded.TenantId, ct);
        var originalStamp = tenantOne.ConcurrencyStamp;
        Assert.Equal(originalStamp, tenantTwo.ConcurrencyStamp);

        // Contexto 1 aplica cuota 25 y persiste correctamente
        Assert.True(tenantOne.TryUpdateQuota(25, clock.GetUtcNow(), out var statusOne, out _));
        Assert.Equal(TenantQuotaUpdateStatus.Updated, statusOne);
        Assert.True(await Saas.Platform.Api.Features.Tenants.TenantLifecyclePersistence.TrySaveChangesWithConcurrencyAsync(ctxOne, ct));

        // Contexto 2 parte de la misma versión original, modifica nombre e intenta persistir -> DbUpdateConcurrencyException capturada (false)
        Assert.True(tenantTwo.TryUpdateAdministrativeData(true, "Escritura Obsoleta", false, null, clock.GetUtcNow().AddSeconds(1), out var changedTwo, out _));
        Assert.True(changedTwo);
        Assert.False(await Saas.Platform.Api.Features.Tenants.TenantLifecyclePersistence.TrySaveChangesWithConcurrencyAsync(ctxTwo, ct));

        await using var verifyDb = fixture.CreateDbContext(dbConn);
        var persisted = await verifyDb.Tenants.AsNoTracking().SingleAsync(t => t.Id == seeded.TenantId, ct);
        Assert.Equal(25, persisted.MaxActiveAccounts);
        Assert.Equal($"Clínica clinica-ef-race", persisted.Name);
        Assert.NotEqual(originalStamp, persisted.ConcurrencyStamp);
    }

    private sealed record SeededTenantInfo(Guid TenantId, Guid OperationId, DateTimeOffset? CompletedAtUtc, byte[] Fingerprint);

    private async Task<string> CreateMigratedDbAsync(string prefix, CancellationToken ct)
    {
        var dbConn = await fixture.CreateEmptyDatabaseAsync($"plat06_{prefix}_{Guid.NewGuid():N}", ct);
        await using var ctx = fixture.CreateDbContext(dbConn);
        await ctx.Database.MigrateAsync(ct);
        return dbConn;
    }

    private async Task<SeededTenantInfo> SeedTenantWithCompletedProvisioningAsync(
        string dbConn,
        string slug,
        MutableTimeProvider clock,
        int maxAccounts,
        bool makeActive,
        CancellationToken ct)
    {
        await using var ctx = fixture.CreateDbContext(dbConn);
        var reg = new RegisterTenantHandler(ctx, clock, NullLogger<RegisterTenantHandler>.Instance);
        var created = await reg.HandleAsync(
            new RegisterTenantCommand(slug, $"Clínica {slug}", $"contacto@{slug}.test", "Dra. Admin Inicial", $"admin.inicial@{slug}.test", maxAccounts),
            ct);
        Assert.Equal(RegisterTenantStatus.Created, created.Status);

        var tenantId = created.Tenant!.Id;
        var opId = created.Tenant.InitialProvisioning!.OperationId;
        var leaseStore = new ProvisioningLeaseStore(ctx);

        var acq = await leaseStore.TryAcquireNextAsync("worker-seed", clock.GetUtcNow(), TimeSpan.FromMinutes(2), 4, ct);
        Assert.NotNull(acq);
        Assert.True(await leaseStore.TryRecordStageConfirmedAsync(acq.Token, ProvisioningStage.InfrastructureInstance, $"saas-tenant-databases/{CloudNativePgClusterSpec.BuildClusterName(tenantId)}@uid-seed", clock.GetUtcNow(), ct));
        Assert.True(await leaseStore.TryRecordStageConfirmedAsync(acq.Token, ProvisioningStage.ServiceDatabases, null, clock.GetUtcNow(), ct));
        var fp = Enumerable.Range(0, 32).Select(i => unchecked((byte)i)).ToArray();
        Assert.Equal(ClinicalKeyEvidencePersistStatus.Persisted, await leaseStore.TryPersistClinicalEncryptionKeyEvidenceAsync(acq.Token, 1u, fp, clock.GetUtcNow(), ct));
        Assert.True(await leaseStore.TryRecordStageConfirmedAsync(acq.Token, ProvisioningStage.ClinicalPreparation, "20261129043333_InitialClinicalSchema", clock.GetUtcNow(), ct));
        Assert.True(await leaseStore.TryRecordStageConfirmedAsync(acq.Token, ProvisioningStage.IdentityPreparation, "aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee", clock.GetUtcNow(), ct));

        DateTimeOffset? completedAt = null;
        if (makeActive)
        {
            clock.Advance(TimeSpan.FromSeconds(5));
            var act = await leaseStore.TryCompleteAndActivateTenantAsync(acq.Token, tenantId, clock, true, true, ct);
            Assert.Equal(TenantActivationStatus.Activated, act.Status);
            completedAt = act.CompletedAtUtc;

            var planCode = $"p06-{slug}";
            Assert.True(Plan.TryCreate(planCode, $"Plan {slug}", Math.Max(maxAccounts, 100), clock.GetUtcNow(), out var plan, out _));
            await using var subCtx = fixture.CreateDbContext(dbConn);
            subCtx.Plans.Add(plan!);
            var tenant = await subCtx.Tenants.SingleAsync(t => t.Id == tenantId, ct);
            var todayGmt6 = TenantCommercialValidityEvaluator.GetGmtMinus6Date(clock.GetUtcNow());
            Assert.True(tenant.TryAssignCommercialConditions(plan!, todayGmt6.AddDays(-1), todayGmt6.AddDays(30), clock.GetUtcNow(), out _, out _));
            await subCtx.SaveChangesAsync(ct);
        }
        else
        {
            Assert.True(await leaseStore.TryReleaseWithRecoverableFailureAsync(
                acq.Token,
                null,
                "REAL_ACTIVATION_NOT_ENABLED",
                "Parked before activation.",
                clock.GetUtcNow(),
                clock.GetUtcNow(),
                manualInterventionRequired: false,
                ct));
        }

        return new SeededTenantInfo(tenantId, opId, completedAt, fp);
    }

    private static async Task<Guid> SeedLegacyTenantWithNullQuotaAsync(
        string dbConn,
        string slug,
        TimeProvider clock,
        CancellationToken ct)
    {
        var id = Guid.NewGuid();
        var now = clock.GetUtcNow();
        await using var conn = new NpgsqlConnection(dbConn);
        await conn.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand(
            """
            INSERT INTO platform.tenants
                (id, public_id, name, contact_email, max_active_accounts, operational_state, created_at_utc, updated_at_utc, concurrency_stamp)
            VALUES
                (@id, @slug, @name, @email, NULL, 'PENDIENTE_ADMIN', @now, @now, @stamp);
            """,
            conn);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("slug", slug);
        cmd.Parameters.AddWithValue("name", $"Clínica {slug}");
        cmd.Parameters.AddWithValue("email", $"contacto@{slug}.test");
        cmd.Parameters.AddWithValue("now", now);
        cmd.Parameters.AddWithValue("stamp", Guid.NewGuid());
        Assert.Equal(1, await cmd.ExecuteNonQueryAsync(ct));
        return id;
    }

    private static async Task AssertProvisioningHistoryUntouchedAsync(string dbConn, SeededTenantInfo seeded, CancellationToken ct)
    {
        await using var conn = new NpgsqlConnection(dbConn);
        await conn.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand(
            """
            SELECT COUNT(*),
                   MAX(status),
                   MAX(completed_at_utc),
                   MAX(initial_admin_email),
                   MAX(clinical_migration_version),
                   MAX(clinical_encryption_key_version)
            FROM platform.tenant_provisioning_operations
            WHERE tenant_id = @tenantId;
            """,
            conn);
        cmd.Parameters.AddWithValue("tenantId", seeded.TenantId);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        Assert.True(await reader.ReadAsync(ct));
        Assert.Equal(1L, reader.GetInt64(0));
        Assert.Equal("COMPLETED", reader.GetString(1));
        Assert.Equal(seeded.CompletedAtUtc, reader.GetFieldValue<DateTimeOffset>(2));
        Assert.StartsWith("admin.inicial@clinica-", reader.GetString(3), StringComparison.Ordinal);
        Assert.Equal("20261129043333_InitialClinicalSchema", reader.GetString(4));
        Assert.Equal(1L, reader.GetInt64(5));
    }

    private async Task<LifecycleTestHost> StartLifecycleHostAsync(
        string dbConn,
        HttpMessageHandler identityHandler,
        CancellationToken ct)
    {
        var (httpPort, grpcPort) = AllocateTwoDistinctPorts();
        var pki = InternalGrpcTestPkiBundle.Create();
        var app = PlatformHostFactory.CreateApiApplication(
            [
                $"--ConnectionStrings:PlatformDatabase={dbConn}",
                $"--Ports:Http={httpPort}",
                "--AdminApi:Enabled=true",
                $"--Jwt:PublicKeyPem={_tokens.PublicKeyPem}",
                "--IdentityAuth:BaseAddress=http://identity.test.local",
                "--IdentityAuth:TimeoutSeconds=3",
                "--InternalGrpc:Enabled=true",
                $"--InternalGrpc:Port={grpcPort}",
                $"--InternalGrpc:ServerCertificatePath={pki.ServerCertificatePath}",
                $"--InternalGrpc:ServerPrivateKeyPath={pki.ServerPrivateKeyPath}",
                $"--InternalGrpc:Consumers:Identity:ServiceKey={InternalGrpcKey}"
            ],
            builder =>
            {
                builder.Services.AddSingleton<IHttpMessageHandlerBuilderFilter>(new ReplaceIdentityHandlerFilter(identityHandler));
            });

        await app.StartAsync(ct);
        var httpClient = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{httpPort}") };
        var grpcChannel = pki.CreateTrustedChannel(grpcPort);
        return new LifecycleTestHost(app, httpClient, grpcChannel, pki);
    }

    private static StubIdentityHttpHandler CreateActiveSuperAdminStub(Guid subjectId) =>
        new(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                $$"""{"id":"{{subjectId:D}}","tenantId":null,"active":true,"mustChangePassword":false,"role":"SUPER_ADMIN"}""",
                Encoding.UTF8,
                "application/json")
        });

    private static string GetTenantVersionHeader(HttpResponseMessage response)
    {
        Assert.True(response.Headers.TryGetValues(TenantAdminEndpoints.TenantVersionResponseHeader, out var values));
        var version = Assert.Single(values);
        Assert.True(Guid.TryParseExact(version, "D", out var parsed) && parsed != Guid.Empty);
        return version;
    }

    private static HttpRequestMessage CreateHttpRequest(HttpMethod method, string path, string? body, string? bearer, string? expectedVersion = null)
    {
        var req = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            req.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        if (bearer is not null)
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        }

        if (expectedVersion is not null)
        {
            req.Headers.TryAddWithoutValidation(TenantAdminEndpoints.ExpectedTenantVersionRequestHeader, expectedVersion);
        }

        return req;
    }

    private static async Task<HttpResponseMessage> SendGetAsync(HttpClient client, string path, string jwt, CancellationToken ct)
    {
        using var req = CreateHttpRequest(HttpMethod.Get, path, null, jwt);
        return await client.SendAsync(req, ct);
    }

    private static async Task<HttpResponseMessage> SendJsonAsync(HttpClient client, HttpMethod method, string path, string body, string jwt, CancellationToken ct, string? expectedVersion = null)
    {
        using var req = CreateHttpRequest(method, path, body, jwt, expectedVersion);
        return await client.SendAsync(req, ct);
    }

    private static async Task<HttpResponseMessage> SendEmptyPostAsync(HttpClient client, string path, string jwt, CancellationToken ct, string? expectedVersion = null)
    {
        using var req = CreateHttpRequest(HttpMethod.Post, path,
            path.EndsWith("/suspend", StringComparison.Ordinal) ? """{"reason":"Administrative test"}""" : null, jwt, expectedVersion);
        return await client.SendAsync(req, ct);
    }

    private static (int HttpPort, int GrpcPort) AllocateTwoDistinctPorts()
    {
        using var httpListener = new TcpListener(IPAddress.Loopback, 0);
        httpListener.Start();
        var httpPort = ((IPEndPoint)httpListener.LocalEndpoint).Port;

        using var grpcListener = new TcpListener(IPAddress.Loopback, 0);
        grpcListener.Start();
        var grpcPort = ((IPEndPoint)grpcListener.LocalEndpoint).Port;

        return (httpPort, grpcPort);
    }

    private sealed class LifecycleTestHost(Microsoft.AspNetCore.Builder.WebApplication app, HttpClient httpClient, GrpcChannel grpcChannel, InternalGrpcTestPkiBundle pki) : IAsyncDisposable
    {
        private readonly CallInvoker _invoker = grpcChannel.CreateCallInvoker();
        public HttpClient HttpClient { get; } = httpClient;

        public async Task<GetTenantAccessStateResponse> CallGrpcAsync(GetTenantAccessStateRequest request, CancellationToken ct)
        {
            var headers = new Metadata { { InternalGrpcOptions.HeaderName, InternalGrpcKey } };
            return await _invoker.AsyncUnaryCall(GetTenantAccessStateMethod, null, new CallOptions(headers, cancellationToken: ct), request).ResponseAsync;
        }

        public async ValueTask DisposeAsync()
        {
            HttpClient.Dispose();
            grpcChannel.Dispose();
            await app.StopAsync();
            await app.DisposeAsync();
            pki.Dispose();
        }
    }

    private sealed class ReplaceIdentityHandlerFilter(HttpMessageHandler replacement) : IHttpMessageHandlerBuilderFilter
    {
        public Action<HttpMessageHandlerBuilder> Configure(Action<HttpMessageHandlerBuilder> next) => builder =>
        {
            next(builder);
            if (string.Equals(builder.Name, nameof(IIdentityAccountVerifier), StringComparison.Ordinal))
            {
                builder.PrimaryHandler = replacement;
            }
        };
    }

    private sealed class MutableTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset _utcNow = initialUtc;
        public override DateTimeOffset GetUtcNow() => _utcNow;
        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }
}
