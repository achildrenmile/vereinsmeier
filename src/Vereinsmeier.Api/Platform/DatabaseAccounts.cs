using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Vereinsmeier.Api.Platform;

/// <summary>
/// Two database accounts: the owner migrates (ConnectionStrings:Migrations), the app account (ConnectionStrings:Db)
/// reads and writes, but cannot change the schema or existing audit entries. With one connection string there is one
/// account and no grants are touched. See docs/operations/hardening.md.
/// </summary>
public static class DatabaseAccounts
{
    private const long GrantLock = 7300820;
    private const long MigrationLock = 7300821;

    /// <summary>What an account, or a role it can switch to, may do. AuditTable is false before the first migration.</summary>
    public sealed record Rights(bool AuditTable, bool ChangesAudit, bool ChangesSchema);

    /// <summary>Applies the migrations and, with two accounts, sets the rights of the app account afterwards.</summary>
    public static async Task MigrateAsync(VereinsDb appDb, IConfiguration cfg, ILogger log, CancellationToken ct = default)
    {
        var owner = OwnerConnection(cfg);
        var account = AppAccount(cfg);
        // Not in the migration itself: a migration that has begun is never repeated.
        var connection = owner ?? appDb.Database.GetConnectionString();
        if (connection is not null)
            await DatabaseWait.WaitAsync(c => DatabaseWait.ProbeAsync(connection, c), DatabaseWait.Limit(cfg), log, ct: ct);
        if (account is null)
        {
            if (owner is not null)
                throw new InvalidOperationException("ConnectionStrings:Migrations is set, but the app account is unknown. Set Db:AppRole or a user name in ConnectionStrings:Db.");
            await MigrateOneAtATimeAsync(appDb, ct);
            return;
        }

        await using var own = owner is null ? null : new VereinsDb(new DbContextOptionsBuilder<VereinsDb>()
            // Not pooled: the running app must not keep a connection of the owner.
            .UseNpgsql(new NpgsqlConnectionStringBuilder(owner) { Pooling = false }.ConnectionString)
            .UseSnakeCaseNamingConvention().Options);
        var db = own ?? appDb;
        await CreateIfMissingAsync(db, ct);
        await CheckAccountAsync(db, account, ct);
        await MigrateOneAtATimeAsync(db, ct);
        await GrantAsync(db, account, ct);
        log.LogInformation("Database migrated, rights of the account {Account} set", account);
    }

    private static async Task CreateIfMissingAsync(VereinsDb db, CancellationToken ct)
    {
        var creator = db.GetService<IRelationalDatabaseCreator>();
        if (!await creator.ExistsAsync(ct)) await creator.CreateAsync(ct);
    }

    /// <summary>
    /// Several pods may start at the same time. The lock of EF ends with each migration, so with more than one pending a
    /// second process would continue from an outdated list; this one lasts until all are applied.
    /// </summary>
    private static async Task MigrateOneAtATimeAsync(VereinsDb db, CancellationToken ct)
    {
        await CreateIfMissingAsync(db, ct);
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            // The wait can take as long as all migrations of the other process.
            await using (var wait = new NpgsqlCommand($"SELECT pg_advisory_lock({MigrationLock})", (NpgsqlConnection)db.Database.GetDbConnection()) { CommandTimeout = 600 })
                await wait.ExecuteNonQueryAsync(ct);
            await db.Database.MigrateAsync(ct);
            // After a failure the lock ends with the connection; an unlock there could hide the reason.
            await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_unlock({MigrationLock})", ct);
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    /// <summary>
    /// Sets exactly the rights the app needs, in one transaction: other sessions never see a state in between. Runs after
    /// every migration, so new tables are included. The audit table comes last, because the grant before covers all tables.
    /// Ids are identity columns, which need no right on their sequence.
    /// </summary>
    public static async Task GrantAsync(VereinsDb db, string account, CancellationToken ct = default)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            var con = (NpgsqlConnection)db.Database.GetDbConnection();
            await using (var tx = await con.BeginTransactionAsync(ct))
            {
                // Several pods may migrate at the same time.
                await RunAsync(con, $"SELECT pg_advisory_xact_lock({GrantLock})", ct);
                var role = Quote(account);
                var schema = Quote((string)(await ScalarAsync(con, "SELECT current_schema()", ct))!);
                var history = $"{schema}.{Quote(HistoryRepository.DefaultTableName)}";
                await RunAsync(con, $"""
                    GRANT CONNECT ON DATABASE {Quote(con.Database)} TO {role};
                    REVOKE CREATE ON SCHEMA {schema} FROM PUBLIC;
                    REVOKE ALL ON SCHEMA {schema} FROM {role};
                    GRANT USAGE ON SCHEMA {schema} TO {role};
                    REVOKE ALL ON ALL TABLES IN SCHEMA {schema} FROM {role};
                    REVOKE ALL ON ALL SEQUENCES IN SCHEMA {schema} FROM {role};
                    GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA {schema} TO {role};
                    REVOKE ALL ON {history} FROM {role};
                    REVOKE UPDATE, DELETE, TRUNCATE, REFERENCES, TRIGGER ON {schema}.{Quote(AuditTable(db))} FROM {role}, PUBLIC;
                    """, ct);
                await tx.CommitAsync(ct);
            }
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }

        // Rights from elsewhere (membership in another role, a grant by a third account) are not ours to take away.
        var rights = await RightsAsync(db, account, ct);
        if (rights is not { AuditTable: true, ChangesAudit: false, ChangesSchema: false })
            throw new InvalidOperationException($"The database account {account} still has more rights than the app needs " +
                $"(change the audit log: {rights.ChangesAudit}, change the schema: {rights.ChangesSchema}). Check its attributes and role memberships.");
    }

    /// <summary>Asks the database about the rights of the given account, or of the connected one.</summary>
    public static async Task<Rights> RightsAsync(VereinsDb db, string? account = null, CancellationToken ct = default)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            await using var cmd = new NpgsqlCommand("""
                SELECT bool_or(r.rolsuper OR t.relowner = r.oid
                           OR has_table_privilege(r.oid, t.oid, 'UPDATE, DELETE, TRUNCATE, TRIGGER')
                           OR has_any_column_privilege(r.oid, t.oid, 'UPDATE')),
                       bool_or(r.rolsuper OR r.rolcreaterole OR s.nspowner = r.oid
                           OR has_schema_privilege(r.oid, s.oid, 'CREATE')
                           OR has_database_privilege(r.oid, current_database(), 'CREATE')
                           OR EXISTS (SELECT 1 FROM pg_class o WHERE o.relnamespace = s.oid AND o.relowner = r.oid))
                FROM pg_class t JOIN pg_namespace s ON s.oid = t.relnamespace CROSS JOIN pg_roles r
                WHERE t.oid = to_regclass(@audit) AND pg_has_role(coalesce(@account, current_user)::name, r.oid, 'MEMBER')
                """, (NpgsqlConnection)db.Database.GetDbConnection(), db.Database.CurrentTransaction?.GetDbTransaction() as NpgsqlTransaction);
            cmd.Parameters.AddWithValue("audit", Quote(AuditTable(db)));
            cmd.Parameters.Add(new NpgsqlParameter("account", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)account ?? DBNull.Value });
            await using var row = await cmd.ExecuteReaderAsync(ct);
            await row.ReadAsync(ct);
            return row.IsDBNull(0) ? new Rights(false, false, false) : new Rights(true, row.GetBoolean(0), row.GetBoolean(1));
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    /// <summary>What speaks against a limited app account; empty if the app can neither change the audit log nor the schema.</summary>
    public static async Task<IReadOnlyList<string>> ProblemsAsync(VereinsDb db, IConfiguration cfg, CancellationToken ct = default)
    {
        var rights = await RightsAsync(db, ct: ct);
        var problems = new List<string>();
        if (!rights.AuditTable) problems.Add("the audit table was not found");
        if (rights.ChangesAudit) problems.Add("its database account can change or delete audit entries");
        if (rights.ChangesSchema) problems.Add("its database account can change the schema");
        if (OwnerConnection(cfg) is not null) problems.Add("it knows the owner account (ConnectionStrings:Migrations), which belongs only to VM_ROLE=migrate");
        return problems;
    }

    private static string? OwnerConnection(IConfiguration cfg) => NotEmpty(cfg.GetConnectionString("Migrations"));

    private static string? AppAccount(IConfiguration cfg) =>
        NotEmpty(cfg["Db:AppRole"])
        ?? (OwnerConnection(cfg) is null ? null : NotEmpty(new NpgsqlConnectionStringBuilder(cfg.GetConnectionString("Db")).Username));

    /// <summary>Before the migration, so that a wrong setup changes nothing.</summary>
    private static async Task CheckAccountAsync(VereinsDb db, string account, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            await using var cmd = new NpgsqlCommand("SELECT rolsuper OR pg_has_role(oid, current_user, 'MEMBER') FROM pg_roles WHERE rolname = @account",
                (NpgsqlConnection)db.Database.GetDbConnection());
            cmd.Parameters.AddWithValue("account", account);
            switch (await cmd.ExecuteScalarAsync(ct))
            {
                case null: throw new InvalidOperationException($"The database account {account} does not exist. Create it first, see docs/operations/hardening.md.");
                case true: throw new InvalidOperationException($"The app account {account} must be another account than the one that migrates, not a member of it and not a superuser.");
            }
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    private static string AuditTable(VereinsDb db) => db.Model.FindEntityType(typeof(AuditEntry))!.GetTableName()!;
    private static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"") + "\"";
    private static string? NotEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;

    private static async Task RunAsync(NpgsqlConnection con, string sql, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(sql, con);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<object?> ScalarAsync(NpgsqlConnection con, string sql, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(sql, con);
        return await cmd.ExecuteScalarAsync(ct);
    }
}

/// <summary>
/// Looks at the rights of the app's own database account at start. Logs a warning if they are wider than needed;
/// with Db:RequireLimitedAccount the app does not start then, nor if the check is not possible.
/// </summary>
public sealed class DatabaseAccountCheck(IServiceScopeFactory scopes, IConfiguration cfg, ILogger<DatabaseAccountCheck> log) : BackgroundService
{
    public override async Task StartAsync(CancellationToken ct)
    {
        if (!cfg.GetValue("Db:RequireLimitedAccount", false))
        {
            await base.StartAsync(ct); // in the background: the app also starts while the database is down
            return;
        }
        var problems = await ProblemsAsync(ct);
        if (problems.Count > 0)
            throw new InvalidOperationException($"Db:RequireLimitedAccount is set, but {string.Join("; ", problems)}. See docs/operations/hardening.md.");
        log.LogInformation("The database account of the app is limited");
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        try
        {
            var problems = await ProblemsAsync(ct);
            if (problems.Count == 0) log.LogInformation("The database account of the app is limited");
            else log.LogWarning("The app has more database rights than it needs: {Problems}. See docs/operations/hardening.md, section 2", string.Join("; ", problems));
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            log.LogWarning("The rights of the database account could not be checked: {Reason}", e.Message);
        }
        catch (OperationCanceledException) { }
    }

    private async Task<IReadOnlyList<string>> ProblemsAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await DatabaseAccounts.ProblemsAsync(scope.ServiceProvider.GetRequiredService<VereinsDb>(), cfg, ct);
    }
}
