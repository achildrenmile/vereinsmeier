using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Inventory;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Tests;

[Trait("Category", "Integration")]
public class InventoryTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    [Fact]
    public async Task Lend_return_maintenance_and_overdue()
    {
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero));
        var csb = new Npgsql.NpgsqlConnectionStringBuilder(pg.Container.GetConnectionString()) { Database = "i" + Guid.NewGuid().ToString("N") };
        var db = new VereinsDb(new DbContextOptionsBuilder<VereinsDb>().UseNpgsql(csb.ConnectionString).UseSnakeCaseNamingConvention()
            .AddInterceptors(new AuditInterceptor(new SystemActor(), clock)).Options);
        await db.Database.EnsureCreatedAsync();
        var member = new Member { Number = 1, FirstName = "A", LastName = "B", Email = "a@example.org", Status = MemberStatus.Active };
        var former = new Member { Number = 2, FirstName = "C", LastName = "D", Email = "c@example.org", Status = MemberStatus.Left };
        db.Members.AddRange(member, former);
        await db.SaveChangesAsync();
        var inv = new InventoryService(db, clock, new SystemActor());

        var radio = await inv.AddAsync(new("Handfunkgerät", "Funk", "SN123", "Klubheim Schrank 2", 180m, new DateOnly(2025, 5, 1), member.Id, null, new DateOnly(2026, 12, 20)));
        var antenna = await inv.AddAsync(new("Dipol 40 m", "Antenne", null, "Keller", 60m, null, null, null, null));
        Assert.Equal("INV-0001", radio.Label);
        Assert.Equal("INV-0002", antenna.Label);

        await Assert.ThrowsAsync<DomainException>(() => inv.LendAsync(radio.Id, new(former.Id, new DateOnly(2026, 12, 14))));
        await inv.LendAsync(radio.Id, new(member.Id, new DateOnly(2026, 12, 14)));
        await Assert.ThrowsAsync<DomainException>(() => inv.LendAsync(radio.Id, new(member.Id, new DateOnly(2026, 12, 20))));

        clock.Now = clock.Now.AddDays(10);
        Assert.Single(await inv.OverdueAsync());
        Assert.Single(await inv.ChecksDueAsync(30));

        await inv.ReturnAsync(radio.Id, new(ItemCondition.Defective));
        Assert.Empty(await inv.OverdueAsync());
        await Assert.ThrowsAsync<DomainException>(() => inv.LendAsync(radio.Id, new(member.Id, new DateOnly(2027, 1, 1))));

        await inv.RecordMaintenanceAsync(radio.Id, new(new DateOnly(2026, 12, 18), "Akku getauscht", new DateOnly(2027, 12, 18)));
        Assert.Empty(await inv.ChecksDueAsync(30));
        Assert.Equal(new byte[] { 0x89, 0x50 }, InventoryService.LabelQr("https://verein.example", radio)[..2]);
    }
}
