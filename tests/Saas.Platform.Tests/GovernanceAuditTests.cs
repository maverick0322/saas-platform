using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Saas.Platform.Api.Features.Audit;
using Xunit;

namespace Saas.Platform.Tests;

public sealed class GovernanceAuditTests(PostgreSqlFixture fixture)
    : IClassFixture<PostgreSqlFixture>
{
    [Fact]
    public async Task GovernanceAuditService_RecordsAndFiltersByTenantAndEventType()
    {
        var ct = TestContext.Current.CancellationToken;
        var conn = await fixture.CreateEmptyDatabaseAsync($"audit_{Guid.NewGuid():N}", ct);

        await using (var migrateDb = fixture.CreateDbContext(conn))
        {
            await migrateDb.Database.MigrateAsync(ct);
        }

        var t1 = Guid.NewGuid();
        var t2 = Guid.NewGuid();
        var actor = Guid.NewGuid();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 8, 6, 0, 0, TimeSpan.Zero));

        await using (var db = fixture.CreateDbContext(conn))
        {
            var service = new GovernanceAuditService(db, clock, NullLogger<GovernanceAuditService>.Instance);
            await service.RecordAsync(t1, "clinica-uno", "Clínica Uno", "TENANT_REGISTERED", actor, "Alta inicial", ct);
            clock.Advance(TimeSpan.FromMinutes(1));
            await service.RecordAsync(t1, "clinica-uno", "Clínica Uno", "TENANT_SUSPENDED", actor, "Suspensión", ct);
            clock.Advance(TimeSpan.FromMinutes(1));
            await service.RecordAsync(t2, "clinica-dos", "Clínica Dos", "TENANT_REGISTERED", actor, "Alta dos", ct);
        }

        await using (var readDb = fixture.CreateDbContext(conn))
        {
            var service = new GovernanceAuditService(readDb, clock, NullLogger<GovernanceAuditService>.Instance);

            var all = await service.ListAsync(null, null, 1, 20, ct);
            Assert.Equal(3, all.TotalCount);
            Assert.Equal("TENANT_REGISTERED", all.Items[0].EventType);
            Assert.Equal(t2, all.Items[0].TenantId);
            Assert.EndsWith("-06:00", all.Items[0].OccurredAtGmt6, StringComparison.Ordinal);

            var byTenant = await service.ListAsync(t1, null, 1, 20, ct);
            Assert.Equal(2, byTenant.TotalCount);

            var byType = await service.ListAsync(t1, "TENANT_SUSPENDED", 1, 20, ct);
            Assert.Equal(1, byType.TotalCount);
            Assert.Equal("Suspensión", byType.Items[0].Summary);
        }
    }

    private sealed class MutableTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset _utcNow = initialUtc;
        public override DateTimeOffset GetUtcNow() => _utcNow;
        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }
}
