using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Saas.Platform.Api.Domain;
using Saas.Platform.Api.Features.Tenants.DeletePendingTenant;
using Saas.Platform.Api.Features.Tenants.RegisterTenant;
using Saas.Platform.Api.Persistence;
using Xunit;

namespace Saas.Platform.Tests;

public sealed class DeletePendingTenantHandlerTests(PostgreSqlFixture fixture)
    : IClassFixture<PostgreSqlFixture>
{
    [Fact]
    public async Task DeletePendingTenant_RemovesPendingClinic_AndRejectsActiveOrWrongVersion()
    {
        var ct = TestContext.Current.CancellationToken;
        var conn = await fixture.CreateEmptyDatabaseAsync($"del_pending_{Guid.NewGuid():N}", ct);

        await using (var migrateDb = fixture.CreateDbContext(conn))
        {
            await migrateDb.Database.MigrateAsync(ct);
        }

        Guid pendingId;
        string pendingStamp;
        Guid activeId;
        string activeStamp;

        await using (var db = fixture.CreateDbContext(conn))
        {
            var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
            var register = new RegisterTenantHandler(db, clock, NullLogger<RegisterTenantHandler>.Instance);

            var pendingRes = await register.HandleAsync(
                new RegisterTenantCommand("clinica-pendiente-del", "Pendiente", "p@example.test", "Admin P", "ap@example.test", 10),
                ct);
            Assert.Equal(RegisterTenantStatus.Created, pendingRes.Status);
            pendingId = pendingRes.Tenant!.Id;

            var activeRes = await register.HandleAsync(
                new RegisterTenantCommand("clinica-activa-del", "Activa", "a@example.test", "Admin A", "aa@example.test", 10),
                ct);
            Assert.Equal(RegisterTenantStatus.Created, activeRes.Status);
            activeId = activeRes.Tenant!.Id;

            var pendingEntity = await db.Tenants.SingleAsync(t => t.Id == pendingId, ct);
            pendingStamp = pendingEntity.ConcurrencyStamp.ToString("D");

            await db.Tenants
                .Where(t => t.Id == activeId)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.OperationalState, TenantOperationalState.Activa), ct);

            var activeEntity = await db.Tenants.AsNoTracking().SingleAsync(t => t.Id == activeId, ct);
            activeStamp = activeEntity.ConcurrencyStamp.ToString("D");
        }

        // 1. Wrong concurrency stamp -> ConcurrencyConflict
        await using (var db = fixture.CreateDbContext(conn))
        {
            var handler = new DeletePendingTenantHandler(db);
            var badVersion = await handler.HandleAsync(
                new DeletePendingTenantCommand(pendingId, Guid.NewGuid()),
                ct);
            Assert.Equal(DeletePendingTenantStatus.ConcurrencyConflict, badVersion.Status);
        }

        // 2. Active clinic -> InvalidState
        await using (var db = fixture.CreateDbContext(conn))
        {
            var handler = new DeletePendingTenantHandler(db);
            var activeAttempt = await handler.HandleAsync(
                new DeletePendingTenantCommand(activeId, Guid.Parse(activeStamp)),
                ct);
            Assert.Equal(DeletePendingTenantStatus.InvalidState, activeAttempt.Status);
            Assert.Equal("TENANT_NOT_PENDING_ADMIN", activeAttempt.ErrorCode);
        }

        // 3. Pending clinic with matching stamp -> Deleted (and provisioning op removed)
        await using (var db = fixture.CreateDbContext(conn))
        {
            var handler = new DeletePendingTenantHandler(db);
            var deleted = await handler.HandleAsync(
                new DeletePendingTenantCommand(pendingId, Guid.Parse(pendingStamp)),
                ct);
            Assert.Equal(DeletePendingTenantStatus.Deleted, deleted.Status);
        }

        await using (var verifyDb = fixture.CreateDbContext(conn))
        {
            Assert.False(await verifyDb.Tenants.AnyAsync(t => t.Id == pendingId, ct));
            Assert.False(await verifyDb.TenantProvisioningOperations.AnyAsync(op => op.TenantId == pendingId, ct));
            Assert.True(await verifyDb.Tenants.AnyAsync(t => t.Id == activeId, ct));
        }
    }

    private sealed class MutableTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private readonly DateTimeOffset _utcNow = initialUtc;
        public override DateTimeOffset GetUtcNow() => _utcNow;
    }
}
