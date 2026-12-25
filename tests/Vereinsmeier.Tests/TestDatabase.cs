using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using Vereinsmeier.Api.Cash;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Receipts;

namespace Vereinsmeier.Tests;

/// <summary>One database, connected with the account of the app and used by several contexts, like parallel requests of different people.</summary>
internal sealed class TestDatabase
{
    public FixedClock Clock { get; } = new(new DateTimeOffset(2026, 12, 11, 10, 0, 0, TimeSpan.Zero));
    public ClubOptions Club { get; } = new() { Name = "Musterverein", Iban = "AT611904300234573201", ReferencePrefix = "MV", ApprovalThreshold = 100m };
    public string Root { get; } = Directory.CreateTempSubdirectory("vm-db").FullName;
    public string ConnectionString { get; }
    public IFileStore Store { get; set; }

    private readonly PostgresFixture pg;

    private TestDatabase(PostgresFixture pg)
    {
        this.pg = pg;
        ConnectionString = pg.NewDatabase("x");
        Store = new LocalFileStore(Root);
    }

    public static Task<TestDatabase> CreateAsync(PostgresFixture pg) => Task.FromResult(new TestDatabase(pg));

    /// <summary>For changes to the tables, which the app itself may not make.</summary>
    public void AsOwner(string sql) => pg.AsOwner(new NpgsqlConnectionStringBuilder(ConnectionString).Database!, sql);

    public VereinsDb Db(string actor = "kassier") => new(new DbContextOptionsBuilder<VereinsDb>().UseNpgsql(ConnectionString).UseSnakeCaseNamingConvention()
        .AddInterceptors(new AuditInterceptor(new SwitchableActor(actor), Clock)).Options);

    public CashService Cash(VereinsDb db, string actor = "kassier") => new(db, new SwitchableActor(actor), Clock, Options.Create(Club));
    public ExpenseApprovalService Approvals(VereinsDb db, string actor) => new(db, new SwitchableActor(actor), Clock, Options.Create(Club));
    public FeeService Fees(VereinsDb db, string actor = "kassier") => new(db, Options.Create(Club), Cash(db, actor));
    public PaymentService Payments(VereinsDb db, string actor = "kassier") => new(db, Cash(db, actor), new SwitchableActor(actor), Clock);
    public EntryVoidService Voids(VereinsDb db, string actor = "kassier") => new(db, new SwitchableActor(actor), Clock, Options.Create(Club));
    public PaymentCorrectionService Corrections(VereinsDb db, string actor = "kassier") => new(db, Voids(db, actor), Cash(db, actor), new SwitchableActor(actor), Clock);
    public ReceiptService Receipts(VereinsDb db, string actor = "kassier") => new(db, Store, Clock, new SwitchableActor(actor));

    public async Task<T> AddAsync<T>(T entity) where T : class
    {
        await using var db = Db();
        db.Add(entity);
        await db.SaveChangesAsync();
        return entity;
    }

    public async Task<T> ReadAsync<T>(Func<VereinsDb, Task<T>> read)
    {
        await using var db = Db();
        return await read(db);
    }

    /// <summary>
    /// Runs the actions at the same time: all saves wait for the audit lock held here, so that every action has read its
    /// data before the first one writes. Returns the error of each action, or null.
    /// </summary>
    public async Task<string?[]> AtOnceAsync(params Func<VereinsDb, Task>[] actions)
    {
        await using var gate = new NpgsqlConnection(ConnectionString);
        await gate.OpenAsync();
        await using var tx = await gate.BeginTransactionAsync();
        await new NpgsqlCommand("SELECT pg_advisory_xact_lock(7300802)", gate, tx).ExecuteNonQueryAsync();
        var running = actions.Select(a => Task.Run(async () =>
        {
            await using var db = Db();
            try { await a(db); return null; }
            catch (Exception ex) { return (string?)$"{ex.GetType().Name}: {ex.Message}"; }
        })).ToArray();
        // Every action either waits for a lock in the database or is finished.
        for (var i = 0; i < 200; i++)
        {
            await Task.Delay(50);
            await using var watch = new NpgsqlConnection(ConnectionString);
            await watch.OpenAsync();
            var waiting = (long)(await new NpgsqlCommand("SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'", watch).ExecuteScalarAsync())!;
            if (waiting + running.Count(t => t.IsCompleted) >= actions.Length) break;
        }
        await tx.CommitAsync();
        return await Task.WhenAll(running);
    }
}
