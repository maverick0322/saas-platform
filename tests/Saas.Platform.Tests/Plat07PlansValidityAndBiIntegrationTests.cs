using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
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

public sealed class Plat07PlansValidityAndBiIntegrationTests(PostgreSqlFixture fixture)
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
    public async Task PlansAndSubscriptions_EnforceCatalogQuotaLimitsAndTemporalGmt6AccessConsistency()
    {
        var ct = TestContext.Current.CancellationToken;
        var dbConn = await CreateMigratedDbAsync("plans_sub", ct);
        var subjectId = Guid.NewGuid();
        var jwt = _tokens.CreateSuperAdminToken(subjectId: subjectId);
        // 2026-12-01 05:59:50 UTC -> tras +5s de seed queda en 05:59:55 UTC (2026-11-30 23:59:55 GMT-6)
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 1, 5, 59, 50, TimeSpan.Zero));
        var active = await SeedTenantWithCompletedProvisioningAsync(dbConn, "clinica-p07-main", clock, maxAccounts: 15, makeActive: true, ct);

        await using var host = await StartPlat07HostAsync(dbConn, CreateActiveSuperAdminStub(subjectId), clock, ct);

        // 1. Crear planes + conflicto de código duplicado + validación de capacidad
        using var createPlanPro = await SendJsonAsync(
            host.HttpClient,
            HttpMethod.Post,
            "/v1/plans",
            """{"code":"Plan-Pro","name":"Plan Profesional","maxActiveAccounts":20}""",
            jwt,
            ct);
        Assert.Equal(HttpStatusCode.Created, createPlanPro.StatusCode);
        using var planProDoc = JsonDocument.Parse(await createPlanPro.Content.ReadAsStringAsync(ct));
        var planProId = planProDoc.RootElement.GetProperty("id").GetGuid();
        Assert.Equal("plan-pro", planProDoc.RootElement.GetProperty("code").GetString());

        using var createPlanBasic = await SendJsonAsync(
            host.HttpClient,
            HttpMethod.Post,
            "/v1/plans",
            """{"code":"plan-basic","name":"Plan Básico","maxActiveAccounts":10}""",
            jwt,
            ct);
        Assert.Equal(HttpStatusCode.Created, createPlanBasic.StatusCode);
        using var planBasicDoc = JsonDocument.Parse(await createPlanBasic.Content.ReadAsStringAsync(ct));
        var planBasicId = planBasicDoc.RootElement.GetProperty("id").GetGuid();

        using var dupPlan = await SendJsonAsync(
            host.HttpClient,
            HttpMethod.Post,
            "/v1/plans",
            """{"code":"plan-pro","name":"Otro Nombre","maxActiveAccounts":30}""",
            jwt,
            ct);
        Assert.Equal(HttpStatusCode.Conflict, dupPlan.StatusCode);
        using var dupDoc = JsonDocument.Parse(await dupPlan.Content.ReadAsStringAsync(ct));
        Assert.Equal("PLAN_CODE_CONFLICT", dupDoc.RootElement.GetProperty("code").GetString());

        using var badCapPlan = await SendJsonAsync(
            host.HttpClient,
            HttpMethod.Post,
            "/v1/plans",
            """{"code":"plan-zero","name":"Plan Cero","maxActiveAccounts":0}""",
            jwt,
            ct);
        Assert.Equal(HttpStatusCode.BadRequest, badCapPlan.StatusCode);

        // Listar catálogo
        using var listPlans = await SendGetAsync(host.HttpClient, "/v1/plans", jwt, ct);
        Assert.Equal(HttpStatusCode.OK, listPlans.StatusCode);
        using var listPlansDoc = JsonDocument.Parse(await listPlans.Content.ReadAsStringAsync(ct));
        Assert.Equal(2, listPlansDoc.RootElement.GetProperty("items").GetArrayLength());

        // 2. Sin plan asignado -> GET subscription informa NOT_ASSIGNED, MayAuthenticate=false en HTTP/gRPC
        using var subBefore = await SendGetAsync(host.HttpClient, $"/v1/tenants/{active.TenantId:D}/subscription", jwt, ct);
        Assert.Equal(HttpStatusCode.OK, subBefore.StatusCode);
        var version0 = GetTenantVersionHeader(subBefore);
        using var subBeforeDoc = JsonDocument.Parse(await subBefore.Content.ReadAsStringAsync(ct));
        Assert.Equal("NOT_ASSIGNED", subBeforeDoc.RootElement.GetProperty("commercialValidityStatus").GetString());
        Assert.False(subBeforeDoc.RootElement.GetProperty("mayAuthenticate").GetBoolean());

        var grpcNoPlan = await host.CallGrpcAsync(new GetTenantAccessStateRequest { TenantId = active.TenantId.ToString("D") }, ct);
        Assert.Equal(ProtoOperationalState.Activa, grpcNoPlan.State);
        Assert.False(grpcNoPlan.MayAuthenticate);

        // 3. Plan inexistente -> 404 PLAN_NOT_FOUND
        using var missingPlanPut = await SendJsonAsync(
            host.HttpClient,
            HttpMethod.Put,
            $"/v1/tenants/{active.TenantId:D}/subscription",
            $$"""{"planId":"{{Guid.NewGuid():D}}","validFrom":"2026-12-01","validUntil":"2027-01-01"}""",
            jwt,
            ct,
            expectedVersion: version0);
        Assert.Equal(HttpStatusCode.NotFound, missingPlanPut.StatusCode);

        // 4. Plan incompatible con cuota actual (15 > 10) -> 409 QUOTA_EXCEEDS_PLAN_LIMIT sin reducir cuota
        using var incompatiblePut = await SendJsonAsync(
            host.HttpClient,
            HttpMethod.Put,
            $"/v1/tenants/{active.TenantId:D}/subscription",
            $$"""{"planId":"{{planBasicId:D}}","validFrom":"2026-12-01","validUntil":"2027-01-01"}""",
            jwt,
            ct,
            expectedVersion: version0);
        Assert.Equal(HttpStatusCode.Conflict, incompatiblePut.StatusCode);
        using var incompatibleDoc = JsonDocument.Parse(await incompatiblePut.Content.ReadAsStringAsync(ct));
        Assert.Equal("QUOTA_EXCEEDS_PLAN_LIMIT", incompatibleDoc.RootElement.GetProperty("code").GetString());

        // 5. Asignar Plan Pro [2026-12-01, 2027-01-01) en 2026-11-30 23:59:59 GMT-6 -> NOT_STARTED
        using var assignFuture = await SendJsonAsync(
            host.HttpClient,
            HttpMethod.Put,
            $"/v1/tenants/{active.TenantId:D}/subscription",
            $$"""{"planId":"{{planProId:D}}","validFrom":"2026-12-01","validUntil":"2027-01-01"}""",
            jwt,
            ct,
            expectedVersion: version0);
        Assert.Equal(HttpStatusCode.OK, assignFuture.StatusCode);
        var version1 = GetTenantVersionHeader(assignFuture);
        Assert.NotEqual(version0, version1);
        using var assignFutureDoc = JsonDocument.Parse(await assignFuture.Content.ReadAsStringAsync(ct));
        Assert.Equal("NOT_STARTED", assignFutureDoc.RootElement.GetProperty("commercialValidityStatus").GetString());
        Assert.False(assignFutureDoc.RootElement.GetProperty("mayAuthenticate").GetBoolean());

        // No-op PUT subscription conserva versión y UpdatedAtUtc
        using var noOpPut = await SendJsonAsync(
            host.HttpClient,
            HttpMethod.Put,
            $"/v1/tenants/{active.TenantId:D}/subscription",
            $$"""{"planId":"{{planProId:D}}","validFrom":"2026-12-01","validUntil":"2027-01-01"}""",
            jwt,
            ct,
            expectedVersion: version1);
        Assert.Equal(HttpStatusCode.OK, noOpPut.StatusCode);
        Assert.Equal(version1, GetTenantVersionHeader(noOpPut));

        // 6. Avanzar 5 segundos a 2026-12-01 00:00:00 GMT-6 -> VALID en detalle, listado, subscription y gRPC
        clock.Advance(TimeSpan.FromSeconds(5));
        await AssertAllAccessViewsAgreeAsync(host, active.TenantId, jwt, expectedMayAuthenticate: true, expectedValidity: "VALID", ct);

        // 7. UpdateTenantQuota por encima de límite del plan (21 > 20) -> 409 QUOTA_EXCEEDS_PLAN_LIMIT
        using var quotaTooHigh = await SendJsonAsync(
            host.HttpClient,
            HttpMethod.Put,
            $"/v1/tenants/{active.TenantId:D}/quota",
            """{"maxActiveAccounts":21}""",
            jwt,
            ct,
            expectedVersion: version1);
        Assert.Equal(HttpStatusCode.Conflict, quotaTooHigh.StatusCode);
        using var quotaTooHighDoc = JsonDocument.Parse(await quotaTooHigh.Content.ReadAsStringAsync(ct));
        Assert.Equal("QUOTA_EXCEEDS_PLAN_LIMIT", quotaTooHighDoc.RootElement.GetProperty("code").GetString());

        // Reducción de cuota sigue prohibida -> 422
        using var quotaReduce = await SendJsonAsync(
            host.HttpClient,
            HttpMethod.Put,
            $"/v1/tenants/{active.TenantId:D}/quota",
            """{"maxActiveAccounts":12}""",
            jwt,
            ct,
            expectedVersion: version1);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, quotaReduce.StatusCode);

        // Aumento dentro del límite del plan (20 <= 20) -> 200
        using var quotaValid = await SendJsonAsync(
            host.HttpClient,
            HttpMethod.Put,
            $"/v1/tenants/{active.TenantId:D}/quota",
            """{"maxActiveAccounts":20}""",
            jwt,
            ct,
            expectedVersion: version1);
        Assert.Equal(HttpStatusCode.OK, quotaValid.StatusCode);
        var version2 = GetTenantVersionHeader(quotaValid);

        // 8. Avanzar a 2027-01-01 06:00:00 UTC (2027-01-01 00:00:00 GMT-6) -> EXPIRED, pero OperationalState permanece ACTIVA
        clock.Set(new DateTimeOffset(2027, 1, 1, 6, 0, 0, TimeSpan.Zero));
        await AssertAllAccessViewsAgreeAsync(host, active.TenantId, jwt, expectedMayAuthenticate: false, expectedValidity: "EXPIRED", ct);

        // 9. Renovación administrativa ampliando ValidUntil a 2027-02-01 -> vuelve a VALID
        using var renewPut = await SendJsonAsync(
            host.HttpClient,
            HttpMethod.Put,
            $"/v1/tenants/{active.TenantId:D}/subscription",
            $$"""{"planId":"{{planProId:D}}","validFrom":"2026-12-01","validUntil":"2027-02-01"}""",
            jwt,
            ct,
            expectedVersion: version2);
        Assert.Equal(HttpStatusCode.OK, renewPut.StatusCode);
        await AssertAllAccessViewsAgreeAsync(host, active.TenantId, jwt, expectedMayAuthenticate: true, expectedValidity: "VALID", ct);
    }

    [Fact]
    public async Task SuspensionAndReactivation_EnforceCommercialValidityWithoutMutatingOperationalStateOnRenewal()
    {
        var ct = TestContext.Current.CancellationToken;
        var dbConn = await CreateMigratedDbAsync("lifecycle_p07", ct);
        var subjectId = Guid.NewGuid();
        var jwt = _tokens.CreateSuperAdminToken(subjectId: subjectId);
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 15, 18, 0, 0, TimeSpan.Zero));
        var active = await SeedTenantWithCompletedProvisioningAsync(dbConn, "clinica-p07-life", clock, maxAccounts: 10, makeActive: true, ct);

        await using var host = await StartPlat07HostAsync(dbConn, CreateActiveSuperAdminStub(subjectId), clock, ct);

        // Crear plan y asignar vigencia actual [2026-12-01, 2027-01-01)
        using var planResp = await SendJsonAsync(host.HttpClient, HttpMethod.Post, "/v1/plans", """{"code":"plan-std","name":"Estándar","maxActiveAccounts":20}""", jwt, ct);
        var planId = JsonDocument.Parse(await planResp.Content.ReadAsStringAsync(ct)).RootElement.GetProperty("id").GetGuid();

        using var getInitial = await SendGetAsync(host.HttpClient, $"/v1/tenants/{active.TenantId:D}/subscription", jwt, ct);
        var v0 = GetTenantVersionHeader(getInitial);

        using var assignResp = await SendJsonAsync(
            host.HttpClient,
            HttpMethod.Put,
            $"/v1/tenants/{active.TenantId:D}/subscription",
            $$"""{"planId":"{{planId:D}}","validFrom":"2026-12-01","validUntil":"2027-01-01"}""",
            jwt,
            ct,
            expectedVersion: v0);
        var v1 = GetTenantVersionHeader(assignResp);

        // Suspender clínica aunque tenga vigencia válida -> MayAuthenticate = false
        using var suspendResp = await SendEmptyPostAsync(host.HttpClient, $"/v1/tenants/{active.TenantId:D}/suspend", jwt, ct, expectedVersion: v1);
        Assert.Equal(HttpStatusCode.OK, suspendResp.StatusCode);
        var v2 = GetTenantVersionHeader(suspendResp);
        await AssertAllAccessViewsAgreeAsync(host, active.TenantId, jwt, expectedMayAuthenticate: false, expectedValidity: "VALID", ct, expectedState: "SUSPENDIDA");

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

        // Avanzar a fecha vencida y renovar vigencia sobre clínica SUSPENDIDA -> NO la reactiva automáticamente
        clock.Set(new DateTimeOffset(2027, 1, 2, 12, 0, 0, TimeSpan.Zero));
        using var reactivateExpired = await SendEmptyPostAsync(host.HttpClient, $"/v1/tenants/{active.TenantId:D}/reactivate", jwt, ct, expectedVersion: v2);
        Assert.Equal(HttpStatusCode.Conflict, reactivateExpired.StatusCode);
        Assert.Equal("TENANT_REACTIVATION_PREREQUISITE_UNMET", JsonDocument.Parse(await reactivateExpired.Content.ReadAsStringAsync(ct)).RootElement.GetProperty("code").GetString());

        using var renewWhileSuspended = await SendJsonAsync(
            host.HttpClient,
            HttpMethod.Put,
            $"/v1/tenants/{active.TenantId:D}/subscription",
            $$"""{"planId":"{{planId:D}}","validFrom":"2026-12-01","validUntil":"2027-03-01"}""",
            jwt,
            ct,
            expectedVersion: v2);
        Assert.Equal(HttpStatusCode.OK, renewWhileSuspended.StatusCode);
        var v3 = GetTenantVersionHeader(renewWhileSuspended);
        using var renewSusDoc = JsonDocument.Parse(await renewWhileSuspended.Content.ReadAsStringAsync(ct));
        Assert.Equal("SUSPENDIDA", renewSusDoc.RootElement.GetProperty("operationalState").GetString());
        Assert.False(renewSusDoc.RootElement.GetProperty("mayAuthenticate").GetBoolean());

        // Reactivación válida ahora sí transiciona a ACTIVA y conserva aprovisionamiento
        using var reactivateOk = await SendEmptyPostAsync(host.HttpClient, $"/v1/tenants/{active.TenantId:D}/reactivate", jwt, ct, expectedVersion: v3);
        Assert.Equal(HttpStatusCode.OK, reactivateOk.StatusCode);
        await AssertAllAccessViewsAgreeAsync(host, active.TenantId, jwt, expectedMayAuthenticate: true, expectedValidity: "VALID", ct);
        await AssertProvisioningHistoryUntouchedAsync(dbConn, active, ct);
    }

    [Fact]
    public async Task AuthConcurrencyAndBiAggregates_EnforceFailClosedSecurityVersioningAndPlatformOnlyCounts()
    {
        var ct = TestContext.Current.CancellationToken;
        var dbConn = await CreateMigratedDbAsync("bi_conc", ct);
        var subjectId = Guid.NewGuid();
        var jwt = _tokens.CreateSuperAdminToken(subjectId: subjectId);
        var clinicJwt = _tokens.CreateClinicUserToken("ADMIN_CLINICA", Guid.NewGuid());
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 10, 18, 0, 0, TimeSpan.Zero));

        var identityStatus = HttpStatusCode.OK;
        var throwIdentity = false;
        var identityHandler = new StubIdentityHttpHandler(_ =>
        {
            if (throwIdentity)
            {
                throw new HttpRequestException("Simulated Identity outage.");
            }

            return new HttpResponseMessage(identityStatus)
            {
                Content = new StringContent($$"""{"id":"{{subjectId:D}}","tenantId":null,"active":true,"mustChangePassword":false,"role":"SUPER_ADMIN"}""", Encoding.UTF8, "application/json")
            };
        });

        await using var host = await StartPlat07HostAsync(dbConn, identityHandler, clock, ct);

        // 1. Agregados BI vacíos válidos con ceros
        using var emptyStateBi = await SendGetAsync(host.HttpClient, "/v1/bi/aggregates/tenants-by-state", jwt, ct);
        Assert.Equal(HttpStatusCode.OK, emptyStateBi.StatusCode);
        using var emptyStateDoc = JsonDocument.Parse(await emptyStateBi.Content.ReadAsStringAsync(ct));
        Assert.Equal("platform.tenants_by_operational_state", emptyStateDoc.RootElement.GetProperty("kpiKey").GetString());
        Assert.Equal("AVAILABLE", emptyStateDoc.RootElement.GetProperty("status").GetString());
        Assert.Equal(0, emptyStateDoc.RootElement.GetProperty("data").GetProperty("totalTenants").GetInt64());

        // Autorización rechazada en endpoints nuevos y BI
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.HttpClient.SendAsync(CreateHttpRequest(HttpMethod.Get, "/v1/bi/aggregates/contracted-capacity", null, null), ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await host.HttpClient.SendAsync(CreateHttpRequest(HttpMethod.Get, "/v1/bi/aggregates/contracted-capacity", null, clinicJwt), ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await host.HttpClient.SendAsync(CreateHttpRequest(HttpMethod.Post, "/v1/plans", """{"code":"p1","name":"P1","maxActiveAccounts":5}""", clinicJwt), ct)).StatusCode);

        // 2. Poblar planes y clínicas en distintos estados (ACTIVA vigente, ACTIVA vencida, PENDIENTE_ADMIN sin plan, SUSPENDIDA sin plan)
        using var planResp = await SendJsonAsync(host.HttpClient, HttpMethod.Post, "/v1/plans", """{"code":"plan-bi","name":"Plan BI","maxActiveAccounts":30}""", jwt, ct);
        var planId = JsonDocument.Parse(await planResp.Content.ReadAsStringAsync(ct)).RootElement.GetProperty("id").GetGuid();

        var activeValid = await SeedTenantWithCompletedProvisioningAsync(dbConn, "clinica-bi-1", clock, 12, makeActive: true, ct);
        var activeExpired = await SeedTenantWithCompletedProvisioningAsync(dbConn, "clinica-bi-2", clock, 18, makeActive: true, ct);
        var pendingNoPlan = await SeedTenantWithCompletedProvisioningAsync(dbConn, "clinica-bi-3", clock, 10, makeActive: false, ct);

        using var get1 = await SendGetAsync(host.HttpClient, $"/v1/tenants/{activeValid.TenantId:D}/subscription", jwt, ct);
        var v1 = GetTenantVersionHeader(get1);
        using var put1 = await SendJsonAsync(host.HttpClient, HttpMethod.Put, $"/v1/tenants/{activeValid.TenantId:D}/subscription", $$"""{"planId":"{{planId:D}}","validFrom":"2026-12-01","validUntil":"2027-01-01"}""", jwt, ct, expectedVersion: v1);
        Assert.Equal(HttpStatusCode.OK, put1.StatusCode);

        // PUT subscription sin cabecera de versión -> 400 MISSING_TENANT_VERSION
        using var missingVer = await SendJsonAsync(host.HttpClient, HttpMethod.Put, $"/v1/tenants/{activeExpired.TenantId:D}/subscription", $$"""{"planId":"{{planId:D}}","validFrom":"2026-11-01","validUntil":"2026-12-01"}""", jwt, ct);
        Assert.Equal(HttpStatusCode.BadRequest, missingVer.StatusCode);
        Assert.Equal("MISSING_TENANT_VERSION", JsonDocument.Parse(await missingVer.Content.ReadAsStringAsync(ct)).RootElement.GetProperty("code").GetString());

        // PUT subscription con versión obsoleta -> 409 CONCURRENCY_CONFLICT
        using var staleVer = await SendJsonAsync(host.HttpClient, HttpMethod.Put, $"/v1/tenants/{activeValid.TenantId:D}/subscription", $$"""{"planId":"{{planId:D}}","validFrom":"2026-12-01","validUntil":"2027-02-01"}""", jwt, ct, expectedVersion: v1);
        Assert.Equal(HttpStatusCode.Conflict, staleVer.StatusCode);
        Assert.Equal("CONCURRENCY_CONFLICT", JsonDocument.Parse(await staleVer.Content.ReadAsStringAsync(ct)).RootElement.GetProperty("code").GetString());

        using var get2 = await SendGetAsync(host.HttpClient, $"/v1/tenants/{activeExpired.TenantId:D}/subscription", jwt, ct);
        var v2 = GetTenantVersionHeader(get2);
        using var put2 = await SendJsonAsync(host.HttpClient, HttpMethod.Put, $"/v1/tenants/{activeExpired.TenantId:D}/subscription", $$"""{"planId":"{{planId:D}}","validFrom":"2026-11-01","validUntil":"2026-12-01"}""", jwt, ct, expectedVersion: v2);
        Assert.Equal(HttpStatusCode.OK, put2.StatusCode);

        // Fallo cerrado cuando Identity no está disponible en mutaciones -> 503
        throwIdentity = true;
        using var outagePlan = await SendJsonAsync(host.HttpClient, HttpMethod.Post, "/v1/plans", """{"code":"plan-outage","name":"Outage","maxActiveAccounts":5}""", jwt, ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, outagePlan.StatusCode);
        throwIdentity = false;

        // 3. BI tenants-by-state: ACTIVA vencida sigue contando como ACTIVA (2 ACTIVA, 1 PENDIENTE_ADMIN, 0 SUSPENDIDA)
        using var statesBi = await SendGetAsync(host.HttpClient, "/v1/bi/aggregates/tenants-by-state", jwt, ct);
        Assert.Equal(HttpStatusCode.OK, statesBi.StatusCode);
        using var statesDoc = JsonDocument.Parse(await statesBi.Content.ReadAsStringAsync(ct));
        var dataStates = statesDoc.RootElement.GetProperty("data");
        Assert.Equal(3, dataStates.GetProperty("totalTenants").GetInt64());
        Assert.Equal(2, dataStates.GetProperty("byOperationalState").EnumerateArray().Single(x => x.GetProperty("operationalState").GetString() == "ACTIVA").GetProperty("count").GetInt64());
        Assert.Equal(1, dataStates.GetProperty("byOperationalState").EnumerateArray().Single(x => x.GetProperty("operationalState").GetString() == "PENDIENTE_ADMIN").GetProperty("count").GetInt64());

        // 4. BI contracted-capacity: suma cuotas efectivas (12 + 18 + 10 = 40) e identifica explícitamente tenant sin plan
        using var capBi = await SendGetAsync(host.HttpClient, "/v1/bi/aggregates/contracted-capacity", jwt, ct);
        Assert.Equal(HttpStatusCode.OK, capBi.StatusCode);
        using var capDoc = JsonDocument.Parse(await capBi.Content.ReadAsStringAsync(ct));
        var dataCap = capDoc.RootElement.GetProperty("data");
        Assert.Equal(3, dataCap.GetProperty("totalTenants").GetInt64());
        Assert.Equal(2, dataCap.GetProperty("tenantsWithPlan").GetInt64());
        Assert.Equal(1, dataCap.GetProperty("tenantsWithoutPlan").GetInt64());
        Assert.Equal(40, dataCap.GetProperty("totalEffectiveMaxActiveAccounts").GetInt64());
        var noPlanItem = dataCap.GetProperty("tenants").EnumerateArray().Single(x => x.GetProperty("tenantId").GetGuid() == pendingNoPlan.TenantId);
        Assert.False(noPlanItem.GetProperty("hasPlan").GetBoolean());
        Assert.Equal("NOT_ASSIGNED", noPlanItem.GetProperty("commercialValidityStatus").GetString());

        // 5. Conflicto de concurrencia real en PostgreSQL 17 entre dos DbContext EF Core
        await using var ctxOne = fixture.CreateDbContext(dbConn);
        await using var ctxTwo = fixture.CreateDbContext(dbConn);
        var planEntity = await ctxOne.Plans.AsNoTracking().SingleAsync(p => p.Id == planId, ct);
        var tOne = await ctxOne.Tenants.SingleAsync(t => t.Id == activeValid.TenantId, ct);
        var tTwo = await ctxTwo.Tenants.SingleAsync(t => t.Id == activeValid.TenantId, ct);

        Assert.True(tOne.TryAssignCommercialConditions(planEntity, new DateOnly(2026, 12, 1), new DateOnly(2027, 4, 1), clock.GetUtcNow(), out _, out _));
        Assert.True(await Saas.Platform.Api.Features.Tenants.TenantLifecyclePersistence.TrySaveChangesWithConcurrencyAsync(ctxOne, ct));

        Assert.True(tTwo.TryUpdateQuota(25, clock.GetUtcNow().AddSeconds(1), out _, out _, planEntity.MaxActiveAccounts));
        Assert.False(await Saas.Platform.Api.Features.Tenants.TenantLifecyclePersistence.TrySaveChangesWithConcurrencyAsync(ctxTwo, ct));
    }

    [Fact]
    public async Task GetPlanById_FollowsLocationHeader_EnforcesAuthorizationAndHandlesMissingOrInvalidIds()
    {
        var ct = TestContext.Current.CancellationToken;
        var dbConn = await CreateMigratedDbAsync("plan_by_id", ct);
        var subjectId = Guid.NewGuid();
        var jwt = _tokens.CreateSuperAdminToken(subjectId: subjectId);
        var clinicJwt = _tokens.CreateClinicUserToken("ADMIN_CLINICA", Guid.NewGuid());
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));

        await using var host = await StartPlat07HostAsync(dbConn, CreateActiveSuperAdminStub(subjectId), clock, ct);

        using var createResp = await SendJsonAsync(
            host.HttpClient,
            HttpMethod.Post,
            "/v1/plans",
            """{"code":"plan-location","name":"Plan Location Test","maxActiveAccounts":45}""",
            jwt,
            ct);
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
        var location = createResp.Headers.Location?.ToString();
        Assert.False(string.IsNullOrWhiteSpace(location));
        Assert.StartsWith("/v1/plans/", location, StringComparison.Ordinal);

        using var createdDoc = JsonDocument.Parse(await createResp.Content.ReadAsStringAsync(ct));
        var createdId = createdDoc.RootElement.GetProperty("id").GetGuid();

        // Consultar exactamente la ruta anunciada en Location
        using var getByLocation = await SendGetAsync(host.HttpClient, location!, jwt, ct);
        Assert.Equal(HttpStatusCode.OK, getByLocation.StatusCode);
        using var loadedDoc = JsonDocument.Parse(await getByLocation.Content.ReadAsStringAsync(ct));
        Assert.Equal(createdId, loadedDoc.RootElement.GetProperty("id").GetGuid());
        Assert.Equal("plan-location", loadedDoc.RootElement.GetProperty("code").GetString());
        Assert.Equal("Plan Location Test", loadedDoc.RootElement.GetProperty("name").GetString());
        Assert.Equal(45, loadedDoc.RootElement.GetProperty("maxActiveAccounts").GetInt32());

        // Plan inexistente -> 404 PLAN_NOT_FOUND
        using var missingResp = await SendGetAsync(host.HttpClient, $"/v1/plans/{Guid.NewGuid():D}", jwt, ct);
        Assert.Equal(HttpStatusCode.NotFound, missingResp.StatusCode);
        using var missingDoc = JsonDocument.Parse(await missingResp.Content.ReadAsStringAsync(ct));
        Assert.Equal("PLAN_NOT_FOUND", missingDoc.RootElement.GetProperty("code").GetString());

        // UUID inválido -> 400 INVALID_PLAN_ID
        using var invalidIdResp = await SendGetAsync(host.HttpClient, "/v1/plans/not-a-uuid", jwt, ct);
        Assert.Equal(HttpStatusCode.BadRequest, invalidIdResp.StatusCode);
        using var invalidIdDoc = JsonDocument.Parse(await invalidIdResp.Content.ReadAsStringAsync(ct));
        Assert.Equal("INVALID_PLAN_ID", invalidIdDoc.RootElement.GetProperty("code").GetString());

        // Actores no autorizados rechazados (401 anónimo, 403 rol clínico)
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.HttpClient.SendAsync(CreateHttpRequest(HttpMethod.Get, location!, null, null), ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await host.HttpClient.SendAsync(CreateHttpRequest(HttpMethod.Get, location!, null, clinicJwt), ct)).StatusCode);
    }

    [Fact]
    public async Task UpsertTenantSubscription_WhenIdentityUnavailableOrInactive_FailsClosedAndPreservesPersistedState()
    {
        var ct = TestContext.Current.CancellationToken;
        var dbConn = await CreateMigratedDbAsync("sub_failclosed", ct);
        var subjectId = Guid.NewGuid();
        var jwt = _tokens.CreateSuperAdminToken(subjectId: subjectId);
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));
        var active = await SeedTenantWithCompletedProvisioningAsync(dbConn, "clinica-sub-fc", clock, maxAccounts: 10, makeActive: true, ct);

        var identityActive = true;
        var throwIdentity = false;
        var identityHandler = new StubIdentityHttpHandler(_ =>
        {
            if (throwIdentity)
            {
                throw new HttpRequestException("Simulated Identity outage.");
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    $$"""{"id":"{{subjectId:D}}","tenantId":null,"active":{{(identityActive ? "true" : "false")}},"mustChangePassword":false,"role":"SUPER_ADMIN"}""",
                    Encoding.UTF8,
                    "application/json")
            };
        });

        await using var host = await StartPlat07HostAsync(dbConn, identityHandler, clock, ct);

        using var planResp = await SendJsonAsync(host.HttpClient, HttpMethod.Post, "/v1/plans", """{"code":"plan-fc","name":"Plan FailClosed","maxActiveAccounts":20}""", jwt, ct);
        Assert.Equal(HttpStatusCode.Created, planResp.StatusCode);
        var planId = JsonDocument.Parse(await planResp.Content.ReadAsStringAsync(ct)).RootElement.GetProperty("id").GetGuid();

        using var initialSub = await SendGetAsync(host.HttpClient, $"/v1/tenants/{active.TenantId:D}/subscription", jwt, ct);
        var versionBefore = GetTenantVersionHeader(initialSub);

        await using var snapshotDb = fixture.CreateDbContext(dbConn);
        var beforeTenant = await snapshotDb.Tenants.AsNoTracking().SingleAsync(t => t.Id == active.TenantId, ct);

        // 1. Identity no disponible -> 503 ServiceUnavailable
        throwIdentity = true;
        using var outageResp = await SendJsonAsync(
            host.HttpClient,
            HttpMethod.Put,
            $"/v1/tenants/{active.TenantId:D}/subscription",
            $$"""{"planId":"{{planId:D}}","validFrom":"2026-12-01","validUntil":"2027-01-01"}""",
            jwt,
            ct,
            expectedVersion: versionBefore);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, outageResp.StatusCode);

        // 2. SuperAdmin no vigente (active=false) -> 403 Forbidden
        throwIdentity = false;
        identityActive = false;
        using var inactiveActorResp = await SendJsonAsync(
            host.HttpClient,
            HttpMethod.Put,
            $"/v1/tenants/{active.TenantId:D}/subscription",
            $$"""{"planId":"{{planId:D}}","validFrom":"2026-12-01","validUntil":"2027-01-01"}""",
            jwt,
            ct,
            expectedVersion: versionBefore);
        Assert.Equal(HttpStatusCode.Forbidden, inactiveActorResp.StatusCode);

        // 3. PlanId, ValidFrom, ValidUntil, UpdatedAtUtc y ConcurrencyStamp intactos en PostgreSQL
        await using var verifyDb = fixture.CreateDbContext(dbConn);
        var afterTenant = await verifyDb.Tenants.AsNoTracking().SingleAsync(t => t.Id == active.TenantId, ct);
        Assert.Equal(beforeTenant.PlanId, afterTenant.PlanId);
        Assert.Equal(beforeTenant.ValidFrom, afterTenant.ValidFrom);
        Assert.Equal(beforeTenant.ValidUntil, afterTenant.ValidUntil);
        Assert.Equal(beforeTenant.UpdatedAtUtc, afterTenant.UpdatedAtUtc);
        Assert.Equal(beforeTenant.ConcurrencyStamp, afterTenant.ConcurrencyStamp);
    }

    [Fact]
    public async Task EfCoreMigrationFromPlat06ToPlat07_PreservesExistingTenantsAndEvidence_WithZeroPendingChanges()
    {
        var ct = TestContext.Current.CancellationToken;
        var dbConn = await fixture.CreateEmptyDatabaseAsync($"plat07_mig_{Guid.NewGuid():N}", ct);

        // 1. Migrar hasta el esquema previo (PLAT-06 / PLAT-H04) e insertar datos existentes
        await using (var prevDb = fixture.CreateDbContext(dbConn))
        {
            var migrator = prevDb.Database.GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrator>();
            await migrator.MigrateAsync("20261129070000_AddClinicalEncryptionKeyEvidence", ct);
        }

        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));
        var tenantId = Guid.NewGuid();
        var opId = Guid.NewGuid();
        var completedAt = clock.GetUtcNow();
        var fp = Enumerable.Range(0, 32).Select(i => unchecked((byte)i)).ToArray();

        // Insertar registro ACTIVA y su operación COMPLETED bajo el esquema PLAT-06 (sin plan_id/valid_from/valid_until)
        await using (var conn = new NpgsqlConnection(dbConn))
        {
            await conn.OpenAsync(ct);
            await using var cmd = new NpgsqlCommand(
                """
                INSERT INTO platform.tenants
                    (id, public_id, name, contact_email, max_active_accounts, operational_state, created_at_utc, updated_at_utc, concurrency_stamp)
                VALUES
                    (@tenantId, 'clinica-mig-p06', 'Clínica Migrada P06', 'contacto@clinica-mig-p06.test', 14, 'ACTIVA', @now, @now, @stamp);

                INSERT INTO platform.tenant_provisioning_operations
                    (id, tenant_id, provisioning_request_id, status, initial_admin_full_name, initial_admin_email,
                     infrastructure_stage_state, service_databases_stage_state, clinical_stage_state, identity_stage_state,
                     infrastructure_resource_ref, clinical_migration_version, clinical_encryption_key_version, clinical_encryption_key_fingerprint,
                     initial_admin_account_id, attempt_count, manual_intervention_required, lease_version,
                     created_at_utc, updated_at_utc, last_attempt_at_utc, completed_at_utc, concurrency_stamp)
                VALUES
                    (@opId, @tenantId, @reqId, 'COMPLETED', 'Dra. Migrada', 'admin@clinica-mig-p06.test',
                     'CONFIRMED', 'CONFIRMED', 'CONFIRMED', 'CONFIRMED',
                     'saas-tenant-databases/pg-mig-p06@uid-mig', '20261129043333_InitialClinicalSchema', 1, @fp,
                     'aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee', 1, FALSE, 1,
                     @now, @now, @now, @now, @opStamp);
                """,
                conn);
            cmd.Parameters.AddWithValue("tenantId", tenantId);
            cmd.Parameters.AddWithValue("now", completedAt);
            cmd.Parameters.AddWithValue("stamp", Guid.NewGuid());
            cmd.Parameters.AddWithValue("opId", opId);
            cmd.Parameters.AddWithValue("reqId", $"req-{opId:N}"[..32]);
            cmd.Parameters.AddWithValue("fp", fp);
            cmd.Parameters.AddWithValue("opStamp", Guid.NewGuid());
            await cmd.ExecuteNonQueryAsync(ct);
        }

        var seeded = new SeededTenantInfo(tenantId, opId, completedAt, fp);

        // 2. Aplicar migración completa PLAT-07
        await using (var upgradedDb = fixture.CreateDbContext(dbConn))
        {
            await upgradedDb.Database.MigrateAsync(ct);
            Assert.False(upgradedDb.Database.HasPendingModelChanges());

            var tenant = await upgradedDb.Tenants.AsNoTracking().SingleAsync(t => t.Id == seeded.TenantId, ct);
            Assert.Null(tenant.PlanId);
            Assert.Null(tenant.ValidFrom);
            Assert.Null(tenant.ValidUntil);
            Assert.Equal(DomainOperationalState.Activa, tenant.OperationalState);
            Assert.Equal(CommercialValidityStatus.NotAssigned, tenant.EvaluateCommercialValidity(clock.GetUtcNow()));
            Assert.False(tenant.CanAuthenticateAt(clock.GetUtcNow()));
        }

        await AssertProvisioningHistoryUntouchedAsync(dbConn, seeded, ct);
    }

    private sealed record SeededTenantInfo(Guid TenantId, Guid OperationId, DateTimeOffset? CompletedAtUtc, byte[] Fingerprint);

    private async Task<string> CreateMigratedDbAsync(string prefix, CancellationToken ct)
    {
        var dbConn = await fixture.CreateEmptyDatabaseAsync($"plat07_{prefix}_{Guid.NewGuid():N}", ct);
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

    private static async Task AssertAllAccessViewsAgreeAsync(
        Plat07TestHost host,
        Guid tenantId,
        string jwt,
        bool expectedMayAuthenticate,
        string expectedValidity,
        CancellationToken ct,
        string expectedState = "ACTIVA")
    {
        using var detailResp = await SendGetAsync(host.HttpClient, $"/v1/tenants/{tenantId:D}", jwt, ct);
        Assert.Equal(HttpStatusCode.OK, detailResp.StatusCode);
        var detailDoc = JsonDocument.Parse(await detailResp.Content.ReadAsStringAsync(ct));
        Assert.Equal(expectedState, detailDoc.RootElement.GetProperty("operationalState").GetString());
        Assert.Equal(expectedMayAuthenticate, detailDoc.RootElement.GetProperty("mayAuthenticate").GetBoolean());

        using var listResp = await SendGetAsync(host.HttpClient, "/v1/tenants?page=1&pageSize=20", jwt, ct);
        Assert.Equal(HttpStatusCode.OK, listResp.StatusCode);
        var listDoc = JsonDocument.Parse(await listResp.Content.ReadAsStringAsync(ct));
        var listItem = listDoc.RootElement.GetProperty("items").EnumerateArray().Single(x => x.GetProperty("id").GetGuid() == tenantId);
        Assert.Equal(expectedMayAuthenticate, listItem.GetProperty("mayAuthenticate").GetBoolean());

        using var subResp = await SendGetAsync(host.HttpClient, $"/v1/tenants/{tenantId:D}/subscription", jwt, ct);
        Assert.Equal(HttpStatusCode.OK, subResp.StatusCode);
        var subDoc = JsonDocument.Parse(await subResp.Content.ReadAsStringAsync(ct));
        Assert.Equal(expectedValidity, subDoc.RootElement.GetProperty("commercialValidityStatus").GetString());
        Assert.Equal(expectedMayAuthenticate, subDoc.RootElement.GetProperty("mayAuthenticate").GetBoolean());

        var grpcResp = await host.CallGrpcAsync(new GetTenantAccessStateRequest { TenantId = tenantId.ToString("D") }, ct);
        Assert.Equal(expectedMayAuthenticate, grpcResp.MayAuthenticate);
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
        Assert.Equal("20261129043333_InitialClinicalSchema", reader.GetString(3));
        Assert.Equal(1L, reader.GetInt64(4));
    }

    private async Task<Plat07TestHost> StartPlat07HostAsync(
        string dbConn,
        HttpMessageHandler identityHandler,
        TimeProvider timeProvider,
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
                builder.Services.Replace(ServiceDescriptor.Singleton(timeProvider));
                builder.Services.AddSingleton<IHttpMessageHandlerBuilderFilter>(new ReplaceIdentityHandlerFilter(identityHandler));
            });

        await app.StartAsync(ct);
        var httpClient = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{httpPort}") };
        var grpcChannel = pki.CreateTrustedChannel(grpcPort);
        return new Plat07TestHost(app, httpClient, grpcChannel, pki);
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

    private sealed class Plat07TestHost(Microsoft.AspNetCore.Builder.WebApplication app, HttpClient httpClient, GrpcChannel grpcChannel, InternalGrpcTestPkiBundle pki) : IAsyncDisposable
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
        public void Set(DateTimeOffset utcNow) => _utcNow = utcNow;
    }
}
