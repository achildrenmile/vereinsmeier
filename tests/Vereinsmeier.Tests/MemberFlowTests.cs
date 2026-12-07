using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Testcontainers.PostgreSql;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Tests;

public sealed class PostgresFixture : IAsyncLifetime
{
    public PostgreSqlContainer Container { get; } = new PostgreSqlBuilder("postgres:17-alpine").Build();
    public Task InitializeAsync() => Container.StartAsync();
    public Task DisposeAsync() => Container.DisposeAsync().AsTask();
}

public sealed class FixedClock(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;
    public override DateTimeOffset GetUtcNow() => Now;
    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
}

[Trait("Category", "Integration")]
public class MemberFlowTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private static readonly ClubOptions Club = new() { Name = "Musterverein", Iban = "AT611904300234573201", ReferencePrefix = "MV" };

    private async Task<(VereinsDb Db, FixedClock Clock)> NewDbAsync()
    {
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero));
        var csb = new Npgsql.NpgsqlConnectionStringBuilder(pg.Container.GetConnectionString()) { Database = "t" + Guid.NewGuid().ToString("N") };
        var options = new DbContextOptionsBuilder<VereinsDb>()
            .UseNpgsql(csb.ConnectionString)
            .UseSnakeCaseNamingConvention()
            .AddInterceptors(new AuditInterceptor(new SystemActor(), clock))
            .Options;
        var db = new VereinsDb(options);
        await db.Database.EnsureCreatedAsync();
        return (db, clock);
    }

    private static ApplicationInput Application(string last, string email, string category = "single") =>
        new("Test", last, email, null, "oe8xxx", null, null, null, null, category, true, null);

    [Fact]
    public async Task Application_admission_fee_run_and_bank_import()
    {
        var (db, clock) = await NewDbAsync();
        var members = new MemberService(db, clock, Options.Create(Club));
        var resolutions = new ResolutionService(db, clock);
        var fees = new FeeService(db, Options.Create(Club), new Vereinsmeier.Api.Cash.CashService(db, new SystemActor(), clock, Options.Create(Club)));

        var anna = await members.ApplyAsync(Application("Musterfrau", "Anna@Example.org"));
        Assert.Equal(MemberStatus.Applied, anna.Status);
        Assert.Equal("anna@example.org", anna.Email);
        Assert.Equal("OE8XXX", anna.CallSign);

        // No admission without an adopted Präsidium resolution.
        var rejected = await resolutions.RecordAsync(new(ResolutionBody.Praesidium, "Aufnahme Test", "", 1, 2, 0, null));
        await Assert.ThrowsAsync<DomainException>(() => members.AdmitAsync(anna.Id, rejected.Id, MemberType.Supporting));

        var adopted = await resolutions.RecordAsync(new(ResolutionBody.Praesidium, "Aufnahme Musterfrau", "", 3, 0, 0, null));
        Assert.Equal("P-2026-002", adopted.Label);
        Assert.Equal(new DateOnly(2026, 12, 7), adopted.Date);
        anna = await members.AdmitAsync(anna.Id, adopted.Id, MemberType.Supporting);
        Assert.Equal(1, anna.Number);
        Assert.Equal(MemberStatus.Active, anna.Status);

        // Fee run: one claim, idempotent on rerun.
        var claims = await fees.CreateRunAsync(2027, new DateOnly(2026, 12, 11));
        var claim = Assert.Single(claims);
        Assert.Equal("MV-2027-0001", claim.Reference);
        Assert.Equal(30m, claim.Amount);
        Assert.Empty(await fees.CreateRunAsync(2027, new DateOnly(2026, 12, 11)));

        // Bank import matches by reference and ignores the duplicate on second import.
        BankTransaction Tx() => new() { ExternalId = "REF-1", BookingDate = new DateOnly(2026, 12, 9), Amount = 30m, RemittanceInfo = "MV-2027-0001" };
        var r1 = await fees.ImportAsync([Tx()]);
        Assert.Equal(1, r1.Matched);
        var r2 = await fees.ImportAsync([Tx()]);
        Assert.Equal(1, r2.Duplicates);
        Assert.Equal(ClaimStatus.Paid, (await db.FeeClaims.SingleAsync()).Status);

        // Audit chain is complete and verifies.
        Assert.True(await db.AuditEntries.CountAsync() >= 6);
        Assert.Null(await AuditChain.FirstBrokenAsync(db));
    }

    [Fact]
    public async Task Duplicate_application_and_missing_consent_are_rejected()
    {
        var (db, clock) = await NewDbAsync();
        var members = new MemberService(db, clock, Options.Create(Club));
        await members.ApplyAsync(Application("Huber", "huber@example.org"));
        await Assert.ThrowsAsync<DomainException>(() => members.ApplyAsync(Application("Huber", "HUBER@example.org")));
        await Assert.ThrowsAsync<DomainException>(() => members.ApplyAsync(Application("Maier", "maier@example.org") with { PrivacyConsent = false }));
    }

    [Fact]
    public async Task Termination_for_arrears_needs_a_resolution()
    {
        var (db, clock) = await NewDbAsync();
        var members = new MemberService(db, clock, Options.Create(Club));
        var resolutions = new ResolutionService(db, clock);
        var m = await members.ApplyAsync(Application("Berger", "berger@example.org"));
        var adm = await resolutions.RecordAsync(new(ResolutionBody.Praesidium, "Aufnahme", "", 3, 0, 0, null));
        await members.AdmitAsync(m.Id, adm.Id, MemberType.Supporting);

        await Assert.ThrowsAsync<DomainException>(() => members.ExitAsync(m.Id, ExitReason.Arrears, new DateOnly(2027, 2, 12), null));
        var end = await resolutions.RecordAsync(new(ResolutionBody.Praesidium, "Beendigung wegen Rückstand", "", 3, 0, 0, null));
        var left = await members.ExitAsync(m.Id, ExitReason.Arrears, new DateOnly(2027, 2, 12), end.Id);
        Assert.Equal(MemberStatus.Left, left.Status);
    }

    [Fact]
    public async Task Tampering_with_the_audit_log_is_detected()
    {
        var (db, clock) = await NewDbAsync();
        var members = new MemberService(db, clock, Options.Create(Club));
        await members.ApplyAsync(Application("Koller", "koller@example.org"));
        await members.ApplyAsync(Application("Wagner", "wagner@example.org"));
        var first = await db.AuditEntries.OrderBy(a => a.Id).FirstAsync();
        await db.Database.ExecuteSqlRawAsync("UPDATE audit_entries SET actor = 'mallory' WHERE id = {0}", first.Id);
        Assert.Equal(first.Id, await AuditChain.FirstBrokenAsync(db));
    }
}

[Trait("Category", "Integration")]
public class MigrationTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    [Fact]
    public async Task Migrations_apply_and_match_the_model()
    {
        var csb = new Npgsql.NpgsqlConnectionStringBuilder(pg.Container.GetConnectionString()) { Database = "m" + Guid.NewGuid().ToString("N") };
        var db = new VereinsDb(new DbContextOptionsBuilder<VereinsDb>().UseNpgsql(csb.ConnectionString).UseSnakeCaseNamingConvention().Options);
        await db.Database.MigrateAsync();
        Assert.False(db.Database.HasPendingModelChanges(), "Model changed without a migration: run dotnet ef migrations add");
        Assert.Empty(await db.Database.GetPendingMigrationsAsync());
    }
}
