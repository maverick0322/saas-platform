using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Saas.Platform.Api.Domain;
using Saas.Platform.Api.Features.Tenants.GetTenantAccessState;
using Saas.Platform.Api.Features.Tenants.UpdateTenantBillingApplicability;
using Xunit;

namespace Saas.Platform.Tests;

public sealed class TenantBillingApplicabilityTests(PostgreSqlFixture fixture)
    : IClassFixture<PostgreSqlFixture>
{
    [Fact]
    public void New_Tenant_Defaults_UsesBilling_To_False_Independent_Of_Plan()
    {
        var ok = Tenant.TryRegister(
            "clinica-billing-default",
            "Clínica Billing Default",
            "admin@default.local",
            maxActiveAccounts: 10,
            createdAtUtc: DateTimeOffset.UtcNow,
            out var tenant,
            out var errors);

        Assert.True(ok);
        Assert.Empty(errors);
        Assert.NotNull(tenant);
        Assert.Equal(false, tenant.UsesBilling);
    }

    [Fact]
    public async Task UpdateBillingApplicability_Persists_And_Projects_Via_AccessState_Without_Plan()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = fixture.CreateDbContext();

        var ok = Tenant.TryRegister(
            $"clinica-billing-{Guid.NewGuid():N}"[..24],
            "Clínica Billing Toggle",
            "admin@toggle.local",
            maxActiveAccounts: 12,
            createdAtUtc: new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero),
            out var tenant,
            out _);
        Assert.True(ok);
        Assert.NotNull(tenant);

        db.Tenants.Add(tenant);
        await db.SaveChangesAsync(ct);

        var handler = new UpdateTenantBillingApplicabilityHandler(db, TimeProvider.System);

        var conflict = await handler.HandleAsync(
            new UpdateTenantBillingApplicabilityCommand(tenant.Id, true, Guid.NewGuid()),
            ct);
        Assert.Equal(UpdateTenantBillingApplicabilityStatus.ConcurrencyConflict, conflict.Status);

        var enabled = await handler.HandleAsync(
            new UpdateTenantBillingApplicabilityCommand(tenant.Id, true, tenant.ConcurrencyStamp),
            ct);
        Assert.Equal(UpdateTenantBillingApplicabilityStatus.Updated, enabled.Status);
        Assert.Equal(true, enabled.Tenant!.UsesBilling);

        var accessHandler = new GetTenantAccessStateHandler(db, TimeProvider.System);
        var access = await accessHandler.HandleAsync(GetTenantAccessStateQuery.ByTenantId(tenant.Id), ct);
        Assert.Equal(GetTenantAccessStateStatus.Found, access.Status);
        Assert.Equal(true, access.Tenant!.UsesBilling);

        var disabled = await handler.HandleAsync(
            new UpdateTenantBillingApplicabilityCommand(tenant.Id, false, enabled.Tenant.ConcurrencyStamp),
            ct);
        Assert.Equal(UpdateTenantBillingApplicabilityStatus.Updated, disabled.Status);
        Assert.Equal(false, disabled.Tenant!.UsesBilling);
    }

    [Fact]
    public async Task Legacy_Tenant_With_Null_UsesBilling_Remains_Unconfigured_Until_Explicitly_Set()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = fixture.CreateDbContext();

        var ok = Tenant.TryRegister(
            $"clinica-legacy-{Guid.NewGuid():N}"[..24],
            "Clínica Legacy Billing",
            "admin@legacy.local",
            maxActiveAccounts: 15,
            createdAtUtc: new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero),
            out var tenant,
            out _);
        Assert.True(ok);
        Assert.NotNull(tenant);

        db.Tenants.Add(tenant);
        await db.SaveChangesAsync(ct);

        // Simula fila existente previa a la migración donde uses_billing quedó en NULL.
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE platform.tenants SET uses_billing = NULL WHERE id = {tenant.Id}",
            ct);
        db.ChangeTracker.Clear();

        var accessHandler = new GetTenantAccessStateHandler(db, TimeProvider.System);
        var legacyAccess = await accessHandler.HandleAsync(GetTenantAccessStateQuery.ByTenantId(tenant.Id), ct);
        Assert.Equal(GetTenantAccessStateStatus.Found, legacyAccess.Status);
        Assert.Null(legacyAccess.Tenant!.UsesBilling);

        var reloaded = await db.Tenants.AsNoTracking().SingleAsync(t => t.Id == tenant.Id, ct);
        var updateHandler = new UpdateTenantBillingApplicabilityHandler(db, TimeProvider.System);
        var explicitlyDisabled = await updateHandler.HandleAsync(
            new UpdateTenantBillingApplicabilityCommand(tenant.Id, false, reloaded.ConcurrencyStamp),
            ct);

        Assert.Equal(UpdateTenantBillingApplicabilityStatus.Updated, explicitlyDisabled.Status);
        Assert.Equal(false, explicitlyDisabled.Tenant!.UsesBilling);
    }

    [Theory]
    [InlineData("Agenda")]
    [InlineData("Documents")]
    [InlineData("Prescription")]
    public void TenantAccessConsumer_RequiresIndependentCredential(string consumer)
    {
        var first = InternalGrpcTestPkiBundle.GenerateCredential();
        var second = InternalGrpcTestPkiBundle.GenerateCredential();
        var options = new InternalGrpcOptions
        {
            Enabled = true,
            ServerCertificatePath = "synthetic.pem",
            ServerPrivateKeyPath = "synthetic.key",
            Consumers =
            {
                ["Identity"] = new() { ServiceKey = first },
                [consumer] = new() { ServiceKey = second }
            }
        };
        options.ValidateWhenEnabled(8080);
        var auth = InternalGrpcConsumerAuthenticator.Create(options);
        Assert.Equal(consumer, auth.Authenticate(second));
        Assert.Null(auth.Authenticate(InternalGrpcTestPkiBundle.GenerateCredential()));

        options.Consumers[consumer].ServiceKey = first;
        Assert.Throws<InvalidOperationException>(() => options.ValidateWhenEnabled(8080));
    }

    [Fact]
    public void InternalGrpcOptions_Accepts_Billing_Consumer_With_Independent_Credential()
    {
        var identityKey = InternalGrpcTestPkiBundle.GenerateCredential();
        var clinicalKey = InternalGrpcTestPkiBundle.GenerateCredential();
        var billingKey = InternalGrpcTestPkiBundle.GenerateCredential();

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["InternalGrpc:Enabled"] = "true",
                ["InternalGrpc:Port"] = "8092",
                ["InternalGrpc:ServerCertificatePath"] = "/etc/certs/tls.crt",
                ["InternalGrpc:ServerPrivateKeyPath"] = "/etc/certs/tls.key",
                ["InternalGrpc:Consumers:Identity:ServiceKey"] = identityKey,
                ["InternalGrpc:Consumers:Clinical:ServiceKey"] = clinicalKey,
                ["InternalGrpc:Consumers:Billing:ServiceKey"] = billingKey
            })
            .Build();

        var options = InternalGrpcOptions.FromConfiguration(config);
        options.ValidateWhenEnabled(InternalGrpcOptions.DefaultHttpPort);

        var authenticator = InternalGrpcConsumerAuthenticator.Create(options);
        Assert.Equal(InternalGrpcOptions.IdentityConsumerId, authenticator.Authenticate(identityKey));
        Assert.Equal(InternalGrpcOptions.ClinicalConsumerId, authenticator.Authenticate(clinicalKey));
        Assert.Equal(InternalGrpcOptions.BillingConsumerId, authenticator.Authenticate(billingKey));

        var duplicateConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["InternalGrpc:Enabled"] = "true",
                ["InternalGrpc:Port"] = "8092",
                ["InternalGrpc:ServerCertificatePath"] = "/etc/certs/tls.crt",
                ["InternalGrpc:ServerPrivateKeyPath"] = "/etc/certs/tls.key",
                ["InternalGrpc:Consumers:Identity:ServiceKey"] = identityKey,
                ["InternalGrpc:Consumers:Billing:ServiceKey"] = identityKey
            })
            .Build();

        var duplicateOptions = InternalGrpcOptions.FromConfiguration(duplicateConfig);
        var ex = Assert.Throws<InvalidOperationException>(() =>
            duplicateOptions.ValidateWhenEnabled(InternalGrpcOptions.DefaultHttpPort));
        Assert.Contains("independent credentials", ex.Message, StringComparison.OrdinalIgnoreCase);
    }
}
