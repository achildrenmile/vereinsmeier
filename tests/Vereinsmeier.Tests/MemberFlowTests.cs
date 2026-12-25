using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Testcontainers.PostgreSql;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Tests;

/// <summary>
/// A PostgreSQL server with the app account and a migrated template database. All test classes share ONE server per test
/// run (starting one container per class cost minutes and held dozens of them at once); every test gets its own database
/// copied from the template. A class that changes server-wide things (roles) uses <see cref="DedicatedPostgresFixture"/>.
/// </summary>
public class PostgresFixture : IAsyncLifetime
{
    /// <summary>The limited account of the app, see <see cref="DatabaseAccounts"/>. The account of the container is the owner.</summary>
    public const string AppAccount = "vm_app";
    private const string Template = "vm_template";

    private sealed record Server(PostgreSqlContainer Container, string Password);

    private static readonly Lazy<Task<Server>> Shared = new(() => StartAsync());
    private Server server = null!;

    protected virtual bool Dedicated => false;

    public PostgreSqlContainer Container => server.Container;

    private static async Task<Server> StartAsync()
    {
        var password = Guid.NewGuid().ToString("N");
        // Throw-away data: no fsync. Many databases at once, each with a few pooled connections.
        var container = new PostgreSqlBuilder("postgres:17-alpine")
            .WithCommand("-c", "fsync=off", "-c", "synchronous_commit=off", "-c", "full_page_writes=off", "-c", "max_connections=1000").Build();
        await container.StartAsync();
        var server = new Server(container, password);
        AsOwner(server, "postgres", $"CREATE ROLE {AppAccount} LOGIN PASSWORD '{password}'");
        await using var db = new VereinsDb(new DbContextOptionsBuilder<VereinsDb>().UseNpgsql(OwnerString(server, Template)).UseSnakeCaseNamingConvention().Options);
        await db.Database.MigrateAsync();
        await DatabaseAccounts.GrantAsync(db, AppAccount);
        return server;
    }

    public async Task InitializeAsync() => server = Dedicated ? await StartAsync() : await Shared.Value;

    /// <summary>The shared server lives until the end of the run (the container reaper removes it).</summary>
    public Task DisposeAsync() => Dedicated ? server.Container.DisposeAsync().AsTask() : Task.CompletedTask;

    /// <summary>
    /// A new migrated database, connected with the app account: use this for every test of the app, so that it runs with
    /// the same rights as in operation. Nothing is left to migrate (Db:MigrateOnStart=false).
    /// </summary>
    public string NewDatabase(string prefix)
    {
        var name = prefix + Guid.NewGuid().ToString("N");
        AsOwner("postgres", $"CREATE DATABASE {name} TEMPLATE {Template}");
        return App(name);
    }

    /// <summary>Idle connections are closed after a second: hundreds of databases share one server.</summary>
    public string App(string database) =>
        new Npgsql.NpgsqlConnectionStringBuilder(Container.GetConnectionString()) { Database = database, Username = AppAccount, Password = server.Password, ConnectionIdleLifetime = 1, ConnectionPruningInterval = 1 }.ConnectionString;

    /// <summary>Not pooled, so that the database can serve as template or be dropped.</summary>
    public string Owner(string database) => OwnerString(server, database);

    private static string OwnerString(Server server, string database) =>
        new Npgsql.NpgsqlConnectionStringBuilder(server.Container.GetConnectionString()) { Database = database, Pooling = false }.ConnectionString;

    /// <summary>For what the app itself must not be able to do, e.g. tampering with the audit log.</summary>
    public void AsOwner(string database, string sql) => AsOwner(server, database, sql);

    private static void AsOwner(Server server, string database, string sql)
    {
        using var con = new Npgsql.NpgsqlConnection(OwnerString(server, database));
        con.Open();
        using var cmd = new Npgsql.NpgsqlCommand(sql, con);
        cmd.ExecuteNonQuery();
    }
}

/// <summary>Own server for a class that creates or changes roles, which are shared by all databases of a server.</summary>
public sealed class DedicatedPostgresFixture : PostgresFixture
{
    protected override bool Dedicated => true;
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

    private Task<(VereinsDb Db, FixedClock Clock)> NewDbAsync()
    {
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero));
        var connection = pg.NewDatabase("t");
        var options = new DbContextOptionsBuilder<VereinsDb>()
            .UseNpgsql(connection)
            .UseSnakeCaseNamingConvention()
            .AddInterceptors(new AuditInterceptor(new SystemActor(), clock))
            .Options;
        return Task.FromResult((new VereinsDb(options), clock));
    }

    [Fact]
    public async Task Application_admission_fee_run_and_bank_import()
    {
        var (db, clock) = await NewDbAsync();
        var members = new MemberService(db, clock: clock);
        var resolutions = new ResolutionService(db, clock);
        var fees = new FeeService(db, Options.Create(Club), new Vereinsmeier.Api.Cash.CashService(db, new SystemActor(), clock, Options.Create(Club)));

        var anna = await LegacyApplications.AddAsync(db, clock, "Musterfrau");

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

        db.CashAccounts.Add(new Vereinsmeier.Api.Cash.CashAccount { Name = "Girokonto", Kind = Vereinsmeier.Api.Cash.AccountKind.Bank, OpeningDate = new DateOnly(2026, 1, 1), IsMainBank = true });
        await db.SaveChangesAsync();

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
    public async Task Termination_for_arrears_needs_a_resolution_from_a_meeting()
    {
        var (db, clock) = await NewDbAsync();
        var members = new MemberService(db, clock: clock);
        var resolutions = new ResolutionService(db, clock);
        var m = await LegacyApplications.AddAsync(db, clock, "Berger");
        var adm = await resolutions.RecordAsync(new(ResolutionBody.Praesidium, "Aufnahme", "", 3, 0, 0, null));
        await members.AdmitAsync(m.Id, adm.Id, MemberType.Supporting);

        await Assert.ThrowsAsync<DomainException>(() => members.ExitAsync(m.Id, ExitReason.Arrears, new DateOnly(2027, 2, 12), null));
        var end = await resolutions.RecordAsync(new(ResolutionBody.Praesidium, "Beendigung wegen Rückstand", "", 3, 0, 0, null));
        var refused = await Assert.ThrowsAsync<DomainException>(() => members.ExitAsync(m.Id, ExitReason.Arrears, new DateOnly(2027, 2, 12), end.Id, ground: "Beitrag offen"));
        Assert.Contains("ohne Sitzung erfasst", refused.Message);

        var meeting = new Meeting { Body = ResolutionBody.Praesidium, StartsAt = clock.Now };
        db.Meetings.Add(meeting);
        (end.MeetingId, end.MemberIds) = (meeting.Id, [m.Id]);
        db.FeeClaims.Add(new FeeClaim { MemberId = m.Id, Year = 2026, Category = "single", Amount = 30m, DueDate = new(2026, 1, 31), NotifiedOn = new(2026, 1, 1), Reference = "MV-2026-0001" });
        await db.SaveChangesAsync();
        var future = await Assert.ThrowsAsync<DomainException>(() => members.ExitAsync(m.Id, ExitReason.Arrears, new DateOnly(2027, 2, 12), end.Id, ground: "Beitrag offen"));
        Assert.Contains("Zukunft", future.Message);
        Assert.Equal(MemberStatus.Active, (await db.Members.AsNoTracking().SingleAsync(x => x.Id == m.Id)).Status);
        db.ChangeTracker.Clear();
        clock.Now = new(2027, 2, 12, 10, 0, 0, TimeSpan.Zero);
        var left = await members.ExitAsync(m.Id, ExitReason.Arrears, new DateOnly(2027, 2, 12), end.Id, ground: "Beitrag offen");
        Assert.Equal(MemberStatus.Left, left.Status);
    }

    [Fact]
    public async Task Tampering_with_the_audit_log_is_detected()
    {
        var (db, clock) = await NewDbAsync();
        await LegacyApplications.AddAsync(db, clock, "Koller");
        await LegacyApplications.AddAsync(db, clock, "Wagner");
        var first = await db.AuditEntries.OrderBy(a => a.Id).FirstAsync();
        pg.AsOwner(db.Database.GetDbConnection().Database, $"UPDATE audit_entries SET actor = 'mallory' WHERE id = {first.Id}");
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
