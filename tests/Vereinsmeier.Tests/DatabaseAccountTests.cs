using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Tests;

/// <summary>Two database accounts: the owner migrates, the app can only add to the audit log. All persons are invented.</summary>
[Trait("Category", "Integration")]
public class DatabaseAccountTests(DedicatedPostgresFixture pg) : IClassFixture<DedicatedPostgresFixture>
{
    private static VereinsDb Db(string connection) =>
        new(new DbContextOptionsBuilder<VereinsDb>().UseNpgsql(connection).UseSnakeCaseNamingConvention()
            .AddInterceptors(new AuditInterceptor(new SystemActor(), TimeProvider.System)).Options);

    private static Member Person(string last, int number) => new() { Number = number, FirstName = "Test", LastName = last, Email = $"{last}@example.org", Status = MemberStatus.Active };

    private string EmptyDatabase()
    {
        var name = "e" + Guid.NewGuid().ToString("N");
        pg.AsOwner("postgres", $"CREATE DATABASE {name}");
        return name;
    }

    /// <summary>Runs the app as an own process, as a container does.</summary>
    private static async Task<(int Code, string Output)> RunAsync(params (string Key, string Value)[] settings)
    {
        var start = new ProcessStartInfo("dotnet", [typeof(VereinsDb).Assembly.Location]) { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = AppContext.BaseDirectory };
        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        start.Environment["ASPNETCORE_URLS"] = "http://127.0.0.1:0";
        // A refusal ends the process with an unhandled exception.
        start.Environment["DOTNET_DbgEnableMiniDump"] = "0";
        foreach (var (key, value) in settings) start.Environment[key] = value;
        using var process = Process.Start(start)!;
        var output = Task.WhenAll(process.StandardOutput.ReadToEndAsync(), process.StandardError.ReadToEndAsync());
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        try
        {
            await process.WaitForExitAsync(limit.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(true);
            Assert.Fail("The process did not end:\n" + string.Concat(await output));
        }
        return (process.ExitCode, string.Concat(await output));
    }

    private static async Task RefusedAsync(string connection, string sql)
    {
        await using var con = new NpgsqlConnection(connection);
        await con.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, con);
        var e = await Assert.ThrowsAsync<PostgresException>(() => cmd.ExecuteNonQueryAsync());
        Assert.True(e.SqlState == PostgresErrorCodes.InsufficientPrivilege, $"{sql}: {e.SqlState} {e.MessageText}");
    }

    [Theory]
    [InlineData("UPDATE audit_entries SET actor = 'mallory'")]
    [InlineData("UPDATE audit_entries SET actor = 'mallory' WHERE false")]
    [InlineData("DELETE FROM audit_entries")]
    [InlineData("TRUNCATE audit_entries")]
    [InlineData("INSERT INTO audit_entries (id, at, actor, entity, entity_id, action, changes, previous_hash, hash) VALUES (1, now(), '', '', gen_random_uuid(), '', '', '', '') ON CONFLICT (id) DO UPDATE SET actor = 'mallory'")]
    [InlineData("SELECT * FROM audit_entries FOR UPDATE")]
    [InlineData("CREATE RULE r AS ON INSERT TO audit_entries DO INSTEAD NOTHING")]
    [InlineData("CREATE TRIGGER t BEFORE INSERT ON audit_entries FOR EACH ROW EXECUTE FUNCTION suppress_redundant_updates_trigger()")]
    [InlineData("ALTER TABLE audit_entries ADD COLUMN x int")]
    [InlineData("ALTER TABLE members DROP COLUMN email")]
    [InlineData("DROP TABLE audit_entries")]
    [InlineData("DROP TABLE members")]
    [InlineData("TRUNCATE members")]
    [InlineData("CREATE TABLE x (id int)")]
    [InlineData("CREATE SCHEMA x")]
    [InlineData("CREATE INDEX x ON members (email)")]
    [InlineData("SELECT setval(pg_get_serial_sequence('audit_entries', 'id'), 1)")]
    [InlineData("DELETE FROM \"__EFMigrationsHistory\"")]
    [InlineData("SET ROLE postgres")]
    public Task The_app_account_is_refused(string sql) => RefusedAsync(pg.NewDatabase("d"), sql);

    [Fact]
    public async Task The_app_account_cannot_give_itself_rights()
    {
        var connection = pg.NewDatabase("d");
        await using (var con = new NpgsqlConnection(connection))
        {
            await con.OpenAsync();
            // PostgreSQL answers with a warning only.
            await using var cmd = new NpgsqlCommand("GRANT ALL ON audit_entries TO vm_app", con);
            await cmd.ExecuteNonQueryAsync();
        }
        await RefusedAsync(connection, "UPDATE audit_entries SET actor = 'mallory'");
    }

    [Fact]
    public async Task The_migrate_command_upgrades_a_database_with_one_account_and_may_run_again()
    {
        // An owner that is no superuser, as in a managed database.
        var password = Guid.NewGuid().ToString("N");
        var name = "u" + Guid.NewGuid().ToString("N");
        pg.AsOwner("postgres", $"CREATE ROLE vm_owner LOGIN PASSWORD '{password}'");
        pg.AsOwner("postgres", $"CREATE DATABASE {name} OWNER vm_owner");
        var owner = new NpgsqlConnectionStringBuilder(pg.Owner(name)) { Username = "vm_owner", Password = password }.ConnectionString;
        await using (var before = Db(owner))
        {
            await before.GetService<IMigrator>().MigrateAsync("20261212133929_MeetingPersons");
            // The member in SQL, because the class may have columns of later migrations; the account for an audit entry from before.
            await before.Database.ExecuteSqlAsync($"""
                INSERT INTO members (id, number, first_name, last_name, email, type, status, fee_category, applied_on)
                VALUES ({Guid.NewGuid()}, 1, 'Test', 'Bestand', 'bestand@example.org', 'Ordinary', 'Active', 'single', '2026-01-01')
                """);
            before.CashAccounts.Add(new() { Name = "Girokonto", OpeningDate = new(2026, 1, 1) });
            await before.SaveChangesAsync();
        }
        Assert.Equal(new DatabaseAccounts.Rights(true, true, true), await DatabaseAccounts.RightsAsync(Db(owner)));

        (string, string)[] job = [("VM_ROLE", "migrate"), ("ConnectionStrings__Migrations", owner), ("Db__AppRole", PostgresFixture.AppAccount)];
        // Two at once, as with one init container per pod, then once more.
        var runs = (await Task.WhenAll(RunAsync(job), RunAsync(job))).Append(await RunAsync(job)).ToList();
        Assert.All(runs, r => Assert.True(r.Code == 0, r.Output));
        Assert.All(runs, r => Assert.DoesNotContain(password, r.Output));

        await using var db = Db(pg.App(name));
        Assert.Equal(new DatabaseAccounts.Rights(true, false, false), await DatabaseAccounts.RightsAsync(db));
        var m = await db.Members.SingleAsync();
        m.City = "Teststadt";
        db.Members.Add(Person("Neu", 2));
        await db.SaveChangesAsync();
        Assert.Equal(3, await db.AuditEntries.CountAsync());
        Assert.Null(await AuditChain.FirstBrokenAsync(db));
        await RefusedAsync(pg.App(name), "DELETE FROM audit_entries");

        // The way back: the owner account still works with the same database.
        await using var back = Db(owner);
        back.Members.Add(Person("Zurueck", 3));
        await back.SaveChangesAsync();
        Assert.Null(await AuditChain.FirstBrokenAsync(back));
    }

    [Fact]
    public async Task Tables_of_later_migrations_are_included_and_the_audit_table_stays_protected()
    {
        var connection = pg.NewDatabase("d");
        var name = new NpgsqlConnectionStringBuilder(connection).Database!;
        pg.AsOwner(name, "CREATE TABLE later (id bigint GENERATED BY DEFAULT AS IDENTITY, text text); GRANT ALL ON ALL TABLES IN SCHEMA public TO vm_app");
        await using (var db = Db(connection)) Assert.True((await DatabaseAccounts.RightsAsync(db)).ChangesAudit);
        await using (var owner = Db(pg.Owner(name))) await DatabaseAccounts.GrantAsync(owner, PostgresFixture.AppAccount);

        await using (var con = new NpgsqlConnection(connection))
        {
            await con.OpenAsync();
            await using var cmd = new NpgsqlCommand("INSERT INTO later (text) VALUES ('x'); UPDATE later SET text = 'y'; DELETE FROM later", con);
            await cmd.ExecuteNonQueryAsync();
        }
        await RefusedAsync(connection, "UPDATE audit_entries SET actor = 'mallory'");
        await RefusedAsync(connection, "TRUNCATE later");
    }

    [Fact]
    public async Task Names_are_quoted()
    {
        const string odd = "App \"x\"; DROP TABLE members; --'";
        var name = new NpgsqlConnectionStringBuilder(pg.NewDatabase("d")).Database!;
        pg.AsOwner(name, $"CREATE ROLE \"{odd.Replace("\"", "\"\"")}\"");
        await using var db = Db(pg.Owner(name));
        await DatabaseAccounts.GrantAsync(db, odd);
        Assert.Equal(new DatabaseAccounts.Rights(true, false, false), await DatabaseAccounts.RightsAsync(db, odd));
        Assert.Equal(0, await db.Members.CountAsync());
    }

    [Theory]
    [InlineData("missing", "", "does not exist")]
    [InlineData("postgres", "", "must be another account")]
    [InlineData("vm_super", "CREATE ROLE vm_super SUPERUSER", "must be another account")]
    [InlineData("vm_member", "CREATE ROLE vm_member NOINHERIT; GRANT postgres TO vm_member", "must be another account")]
    public async Task An_unsuitable_app_account_stops_before_the_migration(string account, string setup, string message)
    {
        var name = EmptyDatabase();
        if (setup.Length > 0) pg.AsOwner(name, setup);
        var (code, output) = await RunAsync(("VM_ROLE", "migrate"), ("ConnectionStrings__Migrations", pg.Owner(name)), ("Db__AppRole", account));
        Assert.NotEqual(0, code);
        Assert.Contains(message, output);
        await using var db = Db(pg.Owner(name));
        Assert.Empty(await db.Database.GetAppliedMigrationsAsync());
    }

    [Theory]
    [InlineData("CREATE ROLE vm_wide1; GRANT pg_write_all_data TO vm_wide1", "vm_wide1")]
    [InlineData("CREATE ROLE vm_wide2 CREATEROLE", "vm_wide2")]
    [InlineData("CREATE ROLE vm_group; GRANT UPDATE (actor) ON audit_entries TO vm_group; CREATE ROLE vm_wide3 NOINHERIT; GRANT vm_group TO vm_wide3", "vm_wide3")]
    public async Task Wider_rights_from_elsewhere_are_reported(string setup, string account)
    {
        var name = new NpgsqlConnectionStringBuilder(pg.NewDatabase("d")).Database!;
        pg.AsOwner(name, setup);
        await using var db = Db(pg.Owner(name));
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseAccounts.GrantAsync(db, account));
        Assert.Contains("more rights", e.Message);
    }

    private static WebApplicationFactory<Program> App(string root, FakeTransport transport, ErrorLog? log, params (string Key, string Value)[] settings) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("VM_ROLE", "all");
            b.UseSetting("Storage:Root", root);
            b.UseSetting("Mail:FromAddress", "verein@example.org");
            b.UseSetting("Mail:SmtpHost", "unused");
            b.UseSetting("Mail:OutboxPollSeconds", "1");
            foreach (var (key, value) in settings) b.UseSetting(key, value);
            b.ConfigureTestServices(s =>
            {
                s.AddSingleton<IMailTransport>(transport);
                if (log is not null) s.AddSingleton<Microsoft.Extensions.Logging.ILoggerProvider>(log);
                s.AddAuthentication(o => { o.DefaultAuthenticateScheme = "test"; o.DefaultChallengeScheme = "test"; })
                    .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>("test", _ => { });
            });
        });

    private static async Task<bool?> AppendOnlyAsync(WebApplicationFactory<Program> app, string role)
    {
        var r = new HttpRequestMessage(HttpMethod.Get, "/api/audit/verify");
        r.Headers.Add("X-Test-Roles", role);
        var answer = await app.CreateClient().SendAsync(r);
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        var json = JsonDocument.Parse(await answer.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(JsonValueKind.Null, json.GetProperty("firstBroken").ValueKind);
        return json.GetProperty("appendOnly").Deserialize<bool?>();
    }

    [Fact]
    public async Task Api_and_workers_run_with_the_app_account_only()
    {
        var root = Directory.CreateTempSubdirectory("vm-accounts").FullName;
        var transport = new FakeTransport();
        var errors = new ErrorLog();
        await using (var app = App(root, transport, errors, ("ConnectionStrings:Db", pg.NewDatabase("d")), ("Db:MigrateOnStart", "false"), ("Db:RequireLimitedAccount", "true")))
        {
            Assert.True(await AppendOnlyAsync(app, "praesident"));
            Assert.Null(await AppendOnlyAsync(app, "kassier"));
            await using (var scope = app.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<VereinsDb>();
                db.Members.Add(Person("Anna", 1));
                await scope.ServiceProvider.GetRequiredService<IMailSender>().SendAsync("anna@example.org", "Test", "Test");
                await db.SaveChangesAsync();
                scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>().CreateProtector("test").Protect([1]);
            }
            // Until the worker has stored the result, not only sent the mail.
            await using var read = app.Services.CreateAsyncScope();
            var mails = read.ServiceProvider.GetRequiredService<VereinsDb>().OutboxMails.AsNoTracking();
            for (var i = 0; i < 300 && !await mails.AnyAsync(m => m.Status == OutboxStatus.Sent); i++) await Task.Delay(100);
            Assert.Equal(OutboxStatus.Sent, (await mails.SingleAsync()).Status);
            Assert.Single(transport.Delivered);
        }
        Assert.NotEmpty(Directory.GetFiles(Path.Combine(root, "keys")));
        Assert.True(errors.Entries.IsEmpty, string.Join("\n", errors.Entries));
        Directory.Delete(root, true);
    }

    [Fact]
    public async Task One_account_still_works_and_is_refused_only_on_request()
    {
        var root = Directory.CreateTempSubdirectory("vm-accounts").FullName;
        // Also creates the database, as before.
        var owner = pg.Owner("s" + Guid.NewGuid().ToString("N"));
        (string, string)[] settings = [("ConnectionStrings:Db", owner), ("Db:MigrateOnStart", "true"), ("VM_ROLE", "api")];
        await using (var app = App(root, new FakeTransport(), null, settings))
            Assert.False(await AppendOnlyAsync(app, "praesident"));

        await using (var strict = App(root, new FakeTransport(), null, [.. settings, ("Db:RequireLimitedAccount", "true")]))
            Assert.Contains("can change or delete audit entries", Assert.ThrowsAny<Exception>(() => strict.CreateClient()).ToString());
        Directory.Delete(root, true);
    }

    [Fact]
    public async Task Migration_at_start_uses_the_owner_and_the_app_continues_with_its_own_account()
    {
        var root = Directory.CreateTempSubdirectory("vm-accounts").FullName;
        var name = EmptyDatabase();
        await using (var app = App(root, new FakeTransport(), null, ("ConnectionStrings:Db", pg.App(name)), ("ConnectionStrings:Migrations", pg.Owner(name)), ("Db:MigrateOnStart", "true"), ("VM_ROLE", "api")))
        {
            // The process still knows the owner account.
            Assert.False(await AppendOnlyAsync(app, "praesident"));
            await using var scope = app.Services.CreateAsyncScope();
            Assert.Equal(new DatabaseAccounts.Rights(true, false, false), await DatabaseAccounts.RightsAsync(scope.ServiceProvider.GetRequiredService<VereinsDb>()));
        }
        Directory.Delete(root, true);
    }

    [Fact]
    public async Task A_restored_dump_works_after_the_migrate_command()
    {
        var name = new NpgsqlConnectionStringBuilder(pg.NewDatabase("d")).Database!;
        await using (var db = Db(pg.App(name)))
        {
            db.Members.Add(Person("Sicherung", 1));
            await db.SaveChangesAsync();
        }
        var target = EmptyDatabase();
        var copy = await pg.Container.ExecAsync(["sh", "-c",
            $"pg_dump -U postgres -Fc --no-owner --no-privileges -f /tmp/{name} {name} && pg_restore -U postgres --exit-on-error --no-owner --no-privileges -d {target} /tmp/{name}"]);
        Assert.True(copy.ExitCode == 0, copy.Stderr);
        await RefusedAsync(pg.App(target), "SELECT count(*) FROM members");

        var (code, output) = await RunAsync(("VM_ROLE", "migrate"), ("ConnectionStrings__Migrations", pg.Owner(target)), ("Db__AppRole", PostgresFixture.AppAccount));
        Assert.True(code == 0, output);
        await using var restored = Db(pg.App(target));
        restored.Members.Add(Person("Danach", 2));
        await restored.SaveChangesAsync();
        Assert.Equal(2, await restored.AuditEntries.CountAsync());
        Assert.Null(await AuditChain.FirstBrokenAsync(restored));
        await RefusedAsync(pg.App(target), "DELETE FROM audit_entries");
    }

    /// <summary>Forwards a local port to the database from the moment it is called, like a database that finishes starting.</summary>
    private static async Task ForwardAsync(int port, string host, int target, CancellationToken stop)
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, port);
        listener.Start();
        try
        {
            while (true)
            {
                var client = await listener.AcceptTcpClientAsync(stop);
                _ = Task.Run(async () =>
                {
                    using var c = client;
                    using var server = new System.Net.Sockets.TcpClient();
                    await server.ConnectAsync(host, target, stop);
                    await Task.WhenAny(c.GetStream().CopyToAsync(server.GetStream(), stop), server.GetStream().CopyToAsync(c.GetStream(), stop));
                }, stop);
            }
        }
        catch (OperationCanceledException) { }
        finally { listener.Stop(); }
    }

    private static int FreePort()
    {
        var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    [Fact]
    public async Task The_migrate_command_waits_for_a_database_that_becomes_reachable_late()
    {
        var real = new NpgsqlConnectionStringBuilder(pg.Owner(EmptyDatabase()));
        var port = FreePort();
        var connection = new NpgsqlConnectionStringBuilder(real.ConnectionString) { Host = "127.0.0.1", Port = port }.ConnectionString;
        using var stop = new CancellationTokenSource();
        var started = Stopwatch.StartNew();
        var late = Task.Run(async () => { await Task.Delay(TimeSpan.FromSeconds(6)); await ForwardAsync(port, real.Host!, real.Port, stop.Token); });
        try
        {
            var (code, output) = await RunAsync(("VM_ROLE", "migrate"), ("ConnectionStrings__Db", connection), ("Db__WaitSeconds", "60"));
            Assert.True(code == 0, output);
            Assert.True(started.Elapsed > TimeSpan.FromSeconds(5), "it did not wait");
            Assert.Contains("is not reachable yet (connection refused)", output);
            Assert.DoesNotContain("Unhandled", output);
            Assert.DoesNotContain(real.Password!, output);
        }
        finally
        {
            stop.Cancel();
            await late;
        }
    }

    [Fact]
    public async Task The_migrate_command_ends_with_one_clear_line_and_code_1_if_the_database_stays_away()
    {
        var connection = new NpgsqlConnectionStringBuilder(pg.Owner(EmptyDatabase())) { Host = "127.0.0.1", Port = FreePort() }.ConnectionString;
        var (code, output) = await RunAsync(("VM_ROLE", "migrate"), ("ConnectionStrings__Db", connection), ("Db__WaitSeconds", "3"));
        Assert.Equal(1, code);
        Assert.Contains("gave up after 3 s", output);
        Assert.DoesNotContain("Unhandled", output);
        Assert.DoesNotContain("   at ", output);
    }

    [Fact]
    public async Task A_wrong_password_ends_the_migrate_command_at_once()
    {
        var connection = new NpgsqlConnectionStringBuilder(pg.Owner(EmptyDatabase())) { Password = "wrong-" + Guid.NewGuid().ToString("N") }.ConnectionString;
        var started = Stopwatch.StartNew();
        var (code, output) = await RunAsync(("VM_ROLE", "migrate"), ("ConnectionStrings__Db", connection), ("Db__WaitSeconds", "60"));
        Assert.Equal(1, code);
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(30), "it waited");
        Assert.DoesNotContain("not reachable yet", output);
        Assert.DoesNotContain("Unhandled", output);
    }
}
