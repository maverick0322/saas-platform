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
    private const string InternalGrpcKey = "plat06-internal-grpc-key-0123456789";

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

        // 1. Consulta inicial entrega ETag coincidente con ConcurrencyStamp
        using var getInitial = await SendGetAsync(host.HttpClient, $"/v1/tenants/{seeded.TenantId:D}", jwt, ct);
        Assert.Equal(HttpStatusCode.OK, getInitial.StatusCode);
        var initialEtag = getInitial.Headers.ETag?.ToString();
        Assert.False(string.IsNullOrWhiteSpace(initialEtag));

        // 2. PATCH parcial (solo name), omitiendo contactEmail
        using var patchName = await SendJsonAsync(
            host.HttpClient,
            HttpMethod.Patch,
            $"/v1/tenants/{seeded.TenantId:D}",
            """{"name":"  Clínica Vida Renovada  "}""",
            jwt,
            ct,
            ifMatch: initialEtag);

        Assert.Equal(HttpStatusCode.OK, patchName.StatusCode);
        var updatedEtag = patchName.Headers.ETag?.ToString();
        Assert.NotNull(updatedEtag);
        Assert.NotEqual(initialEtag, updatedEtag);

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
            ifMatch: updatedEtag);
        Assert.Equal(HttpStatusCode.OK, patchEmail.StatusCode);

        var etagAfterEmail = patchEmail.Headers.ETag?.ToString();
        Assert.NotNull(etagAfterEmail);
        Assert.NotEqual(updatedEtag, etagAfterEmail);

        // 4. Repetición sin cambios efectivos no rota ETag ni UpdatedAtUtc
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
            ifMatch: etagAfterEmail);
        Assert.Equal(HttpStatusCode.OK, noOpPatch.StatusCode);
        Assert.Equal(etagAfterEmail, noOpPatch.Headers.ETag?.ToString());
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
            using var badResp = await SendJsonAsync(host.HttpClient, HttpMethod.Patch, $"/v1/tenants/{seeded.TenantId:D}", badPayload, jwt, ct);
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

        // 1. Aumento válido -> 200 y reflejado en GET + gRPC
        using var incResp = await SendJsonAsync(
            host.HttpClient,
            HttpMethod.Put,
            $"/v1/tenants/{active.TenantId:D}/quota",
            """{"maxActiveAccounts":35}""",
            jwt,
            ct);
        Assert.Equal(HttpStatusCode.OK, incResp.StatusCode);
        var incEtag = incResp.Headers.ETag?.ToString();
        using var incDoc = JsonDocument.Parse(await incResp.Content.ReadAsStringAsync(ct));
        Assert.Equal(35, incDoc.RootElement.GetProperty("maxActiveAccounts").GetInt32());

        var grpcState = await host.CallGrpcAsync(new GetTenantAccessStateRequest { TenantId = active.TenantId.ToString("D") }, ct);
        Assert.Equal(35, grpcState.MaxActiveAccounts);

        // 2. Mismo valor -> 200 sin cambios
        using var sameResp = await SendJsonAsync(
            host.HttpClient,
            HttpMethod.Put,
            $"/v1/tenants/{active.TenantId:D}/quota",
            """{"maxActiveAccounts":35}""",
            jwt,
            ct);
        Assert.Equal(HttpStatusCode.OK, sameResp.StatusCode);
        Assert.Equal(incEtag, sameResp.Headers.ETag?.ToString());

        // 3. Reducción rechazada con 422 QUOTA_REDUCTION_NOT_SUPPORTED
        using var reduceResp = await SendJsonAsync(
            host.HttpClient,
            HttpMethod.Put,
            $"/v1/tenants/{active.TenantId:D}/quota",
            """{"maxActiveAccounts":20}""",
            jwt,
            ct);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, reduceResp.StatusCode);
        using var reduceDoc = JsonDocument.Parse(await reduceResp.Content.ReadAsStringAsync(ct));
        Assert.Equal("QUOTA_REDUCTION_NOT_SUPPORTED", reduceDoc.RootElement.GetProperty("code").GetString());

        // 4. Cuota cero / negativa / nula -> 400
        foreach (var badQuota in new[] { """{"maxActiveAccounts":0}""", """{"maxActiveAccounts":-5}""", """{"maxActiveAccounts":null}""" })
        {
            using var badResp = await SendJsonAsync(host.HttpClient, HttpMethod.Put, $"/v1/tenants/{active.TenantId:D}/quota", badQuota, jwt, ct);
            Assert.Equal(HttpStatusCode.BadRequest, badResp.StatusCode);
        }

        // 5. Establecer cuota cuando estaba null en registro legado -> 200
        using var legacyResp = await SendJsonAsync(
            host.HttpClient,
            HttpMethod.Put,
            $"/v1/tenants/{legacyNullQuotaId:D}/quota",
            """{"maxActiveAccounts":8}""",
            jwt,
            ct);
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

        // 1. Suspender o reactivar PENDIENTE_ADMIN rechazado con 409 (sin omitir aprovisionamiento)
        using var pendSuspend = await SendEmptyPostAsync(host.HttpClient, $"/v1/tenants/{pending.TenantId:D}/suspend", jwt, ct);
        Assert.Equal(HttpStatusCode.Conflict, pendSuspend.StatusCode);

        using var pendReactivate = await SendEmptyPostAsync(host.HttpClient, $"/v1/tenants/{pending.TenantId:D}/reactivate", jwt, ct);
        Assert.Equal(HttpStatusCode.Conflict, pendReactivate.StatusCode);

        // 2. ACTIVA -> SUSPENDIDA
        using var suspendResp = await SendEmptyPostAsync(host.HttpClient, $"/v1/tenants/{active.TenantId:D}/suspend", jwt, ct);
        Assert.Equal(HttpStatusCode.OK, suspendResp.StatusCode);
        var suspendedEtag = suspendResp.Headers.ETag?.ToString();
        using var suspendDoc = JsonDocument.Parse(await suspendResp.Content.ReadAsStringAsync(ct));
        Assert.Equal("SUSPENDIDA", suspendDoc.RootElement.GetProperty("operationalState").GetString());
        Assert.False(suspendDoc.RootElement.GetProperty("mayAuthenticate").GetBoolean());
        var suspendedUpdatedAt = suspendDoc.RootElement.GetProperty("updatedAtUtc").GetString();

        // Idempotente sobre SUSPENDIDA sin mutar timestamps ni ETag
        using var repeatSuspend = await SendEmptyPostAsync(host.HttpClient, $"/v1/tenants/{active.TenantId:D}/suspend", jwt, ct);
        Assert.Equal(HttpStatusCode.OK, repeatSuspend.StatusCode);
        Assert.Equal(suspendedEtag, repeatSuspend.Headers.ETag?.ToString());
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
        using var reactivateResp = await SendEmptyPostAsync(host.HttpClient, $"/v1/tenants/{active.TenantId:D}/reactivate", jwt, ct, ifMatch: suspendedEtag);
        Assert.Equal(HttpStatusCode.OK, reactivateResp.StatusCode);
        var activeEtag = reactivateResp.Headers.ETag?.ToString();
        using var reactDoc = JsonDocument.Parse(await reactivateResp.Content.ReadAsStringAsync(ct));
        Assert.Equal("ACTIVA", reactDoc.RootElement.GetProperty("operationalState").GetString());
        Assert.True(reactDoc.RootElement.GetProperty("mayAuthenticate").GetBoolean());

        // Idempotente sobre ACTIVA
        using var repeatReactivate = await SendEmptyPostAsync(host.HttpClient, $"/v1/tenants/{active.TenantId:D}/reactivate", jwt, ct);
        Assert.Equal(HttpStatusCode.OK, repeatReactivate.StatusCode);
        Assert.Equal(activeEtag, repeatReactivate.Headers.ETag?.ToString());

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

        using var corruptReactivate = await SendEmptyPostAsync(host.HttpClient, $"/v1/tenants/{legacySuspendedId:D}/reactivate", jwt, ct);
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
        var identityBody = $$"""{"id":"{{subjectId:D}}","tenantId":null,"active":true,"role":"SUPER_ADMIN"}""";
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
        identityBody = $$"""{"id":"{{subjectId:D}}","tenantId":null,"active":false,"role":"SUPER_ADMIN"}""";
        using var inactiveSuspend = await SendEmptyPostAsync(host.HttpClient, $"/v1/tenants/{seeded.TenantId:D}/suspend", superAdminJwt, ct);
        Assert.Equal(HttpStatusCode.Forbidden, inactiveSuspend.StatusCode);

        // Identity inaccesible -> 503 fail-closed sin mutar DB
        throwTransport = true;
        using var outageQuota = await SendJsonAsync(host.HttpClient, HttpMethod.Put, $"/v1/tenants/{seeded.TenantId:D}/quota", """{"maxActiveAccounts":99}""", superAdminJwt, ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, outageQuota.StatusCode);

        // DB intacta tras todos los rechazos
        await using var verifyDb = fixture.CreateDbContext(dbConn);
        var unchanged = await verifyDb.Tenants.AsNoTracking().SingleAsync(t => t.Id == seeded.TenantId, ct);
        Assert.Equal(DomainOperationalState.Activa, unchanged.OperationalState);
        Assert.Equal(15, unchanged.MaxActiveAccounts);
        Assert.False(verifyDb.Database.HasPendingModelChanges());
    }

    [Fact]
    public async Task OptimisticConcurrency_DetectsStaleETagsAcrossLifecycleAndInitialActivation()
    {
        var ct = TestContext.Current.CancellationToken;
        var dbConn = await CreateMigratedDbAsync("concurrency", ct);
        var subjectId = Guid.NewGuid();
        var jwt = _tokens.CreateSuperAdminToken(subjectId: subjectId);
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 11, 29, 19, 30, 0, TimeSpan.Zero));
        var active = await SeedTenantWithCompletedProvisioningAsync(dbConn, "clinica-conc", clock, maxAccounts: 10, makeActive: true, ct);

        await using var host = await StartLifecycleHostAsync(dbConn, CreateActiveSuperAdminStub(subjectId), ct);

        using var initialGet = await SendGetAsync(host.HttpClient, $"/v1/tenants/{active.TenantId:D}", jwt, ct);
        var staleEtag = initialGet.Headers.ETag?.ToString();
        Assert.NotNull(staleEtag);

        // 1. Suspensión rota ConcurrencyStamp / ETag
        using var suspendOk = await SendEmptyPostAsync(host.HttpClient, $"/v1/tenants/{active.TenantId:D}/suspend", jwt, ct, ifMatch: staleEtag);
        Assert.Equal(HttpStatusCode.OK, suspendOk.StatusCode);
        var afterSuspendEtag = suspendOk.Headers.ETag?.ToString();
        Assert.NotEqual(staleEtag, afterSuspendEtag);

        // 2. Modificación de cuota o datos con ETag previo -> 409 CONCURRENCY_CONFLICT sin sobrescribir
        using var staleQuota = await SendJsonAsync(host.HttpClient, HttpMethod.Put, $"/v1/tenants/{active.TenantId:D}/quota", """{"maxActiveAccounts":40}""", jwt, ct, ifMatch: staleEtag);
        Assert.Equal(HttpStatusCode.Conflict, staleQuota.StatusCode);
        using var staleQuotaDoc = JsonDocument.Parse(await staleQuota.Content.ReadAsStringAsync(ct));
        Assert.Equal("CONCURRENCY_CONFLICT", staleQuotaDoc.RootElement.GetProperty("code").GetString());

        using var stalePatch = await SendJsonAsync(host.HttpClient, HttpMethod.Patch, $"/v1/tenants/{active.TenantId:D}", """{"name":"No Sobrescribir"}""", jwt, ct, ifMatch: staleEtag);
        Assert.Equal(HttpStatusCode.Conflict, stalePatch.StatusCode);

        // 3. If-Match malformado -> 400 INVALID_IF_MATCH
        using var malformedIfMatch = await SendEmptyPostAsync(host.HttpClient, $"/v1/tenants/{active.TenantId:D}/reactivate", jwt, ct, ifMatch: "not-a-quoted-etag");
        Assert.Equal(HttpStatusCode.BadRequest, malformedIfMatch.StatusCode);

        // 4. Interacción con activación inicial PLAT-05D: un PATCH mientras está PENDIENTE_ADMIN rota concurrency_stamp antes de activar,
        //    pero la activación atómica posterior en Worker sigue completando sobre PENDIENTE_ADMIN sin perder los nuevos datos.
        var pending = await SeedTenantWithCompletedProvisioningAsync(dbConn, "clinica-p05d-p06", clock, maxAccounts: 10, makeActive: false, ct);
        using var patchPending = await SendJsonAsync(
            host.HttpClient,
            HttpMethod.Patch,
            $"/v1/tenants/{pending.TenantId:D}",
            """{"name":"Clínica Actualizada Antes De Activar"}""",
            jwt,
            ct);
        Assert.Equal(HttpStatusCode.OK, patchPending.StatusCode);
        var etagBeforeActivation = patchPending.Headers.ETag?.ToString();

        // Worker activa con PLAT-05D sobre PostgreSQL real
        await using (var workerDb = fixture.CreateDbContext(dbConn))
        {
            var leaseStore = new ProvisioningLeaseStore(workerDb);
            var acquired = await leaseStore.TryAcquireNextAsync("worker-p05d", clock.GetUtcNow(), TimeSpan.FromMinutes(2), 4, ct);
            Assert.NotNull(acquired);
            var actRes = await leaseStore.TryCompleteAndActivateTenantAsync(acquired.Token, pending.TenantId, clock, true, true, ct);
            Assert.Equal(TenantActivationStatus.Activated, actRes.Status);
        }

        // Un ETag anterior a la activación PLAT-05D ya es obsoleto y rechazado con 409
        using var postActivationStaleSuspend = await SendEmptyPostAsync(
            host.HttpClient,
            $"/v1/tenants/{pending.TenantId:D}/suspend",
            jwt,
            ct,
            ifMatch: etagBeforeActivation);
        Assert.Equal(HttpStatusCode.Conflict, postActivationStaleSuspend.StatusCode);

        await using var checkDb = fixture.CreateDbContext(dbConn);
        var finalTenant = await checkDb.Tenants.AsNoTracking().SingleAsync(t => t.Id == pending.TenantId, ct);
        Assert.Equal(DomainOperationalState.Activa, finalTenant.OperationalState);
        Assert.Equal("Clínica Actualizada Antes De Activar", finalTenant.Name);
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
                $"--InternalGrpc:InternalServiceKey={InternalGrpcKey}"
            ],
            builder =>
            {
                builder.Services.AddSingleton<IHttpMessageHandlerBuilderFilter>(new ReplaceIdentityHandlerFilter(identityHandler));
            });

        await app.StartAsync(ct);
        var httpClient = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{httpPort}") };
        var grpcChannel = GrpcChannel.ForAddress($"http://127.0.0.1:{grpcPort}");
        return new LifecycleTestHost(app, httpClient, grpcChannel);
    }

    private static StubIdentityHttpHandler CreateActiveSuperAdminStub(Guid subjectId) =>
        new(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                $$"""{"id":"{{subjectId:D}}","tenantId":null,"active":true,"role":"SUPER_ADMIN"}""",
                Encoding.UTF8,
                "application/json")
        });

    private static HttpRequestMessage CreateHttpRequest(HttpMethod method, string path, string? body, string? bearer, string? ifMatch = null)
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

        if (ifMatch is not null)
        {
            req.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        }

        return req;
    }

    private static async Task<HttpResponseMessage> SendGetAsync(HttpClient client, string path, string jwt, CancellationToken ct)
    {
        using var req = CreateHttpRequest(HttpMethod.Get, path, null, jwt);
        return await client.SendAsync(req, ct);
    }

    private static async Task<HttpResponseMessage> SendJsonAsync(HttpClient client, HttpMethod method, string path, string body, string jwt, CancellationToken ct, string? ifMatch = null)
    {
        using var req = CreateHttpRequest(method, path, body, jwt, ifMatch);
        return await client.SendAsync(req, ct);
    }

    private static async Task<HttpResponseMessage> SendEmptyPostAsync(HttpClient client, string path, string jwt, CancellationToken ct, string? ifMatch = null)
    {
        using var req = CreateHttpRequest(HttpMethod.Post, path, null, jwt, ifMatch);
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

    private sealed class LifecycleTestHost(Microsoft.AspNetCore.Builder.WebApplication app, HttpClient httpClient, GrpcChannel grpcChannel) : IAsyncDisposable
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
