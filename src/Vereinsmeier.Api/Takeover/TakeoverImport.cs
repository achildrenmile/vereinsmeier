using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Takeover;

/// <summary>How a file of a source is read; remembered for the next file.</summary>
/// <param name="Columns">Column name → field. Columns that are not named here are not stored.</param>
/// <param name="KeyColumn">Column with a stable id, e.g. a member number; null: the app uses login or name.</param>
public sealed record ImportLayout(Dictionary<string, TakeoverField>? Columns, string? KeyColumn, TabularOptions? File);

/// <param name="Samples">First values, so that the person recognises the column.</param>
public sealed record ColumnDto(string Name, IReadOnlyList<string> Samples);

public sealed record FieldValueDto(TakeoverField Field, string Value);

public sealed record RowPreviewDto(int Line, IReadOnlyList<FieldValueDto> Values, string Effect);

public sealed record ImportCounts(int Rows, int New, int Updated, int Unchanged, int Missing, int Done);

/// <param name="HiddenColumns">Columns that look like passwords; their content is not shown.</param>
/// <param name="Forgotten">Remembered columns that this file does not have.</param>
public sealed record ImportPreview(string Format, IReadOnlyList<string> Sheets, ImportLayout Layout, IReadOnlyList<ColumnDto> Columns,
    IReadOnlyList<string> HiddenColumns, IReadOnlyList<string> Forgotten, ImportCounts Counts, IReadOnlyList<RowPreviewDto> Rows, IReadOnlyList<string> Notes);

public sealed record ImportResultDto(ImportCounts Counts, IReadOnlyList<string> Notes);

/// <param name="Amounts">Only credits of exactly these amounts; empty: all.</param>
public sealed record BankImportInput(DateOnly? From, DateOnly? To, List<decimal>? Amounts);

/// <summary>A cleaned row before it is compared with the stored ones.</summary>
public sealed record StagedRow(int Line, string Key, string NaturalKey, Dictionary<TakeoverField, string> Data)
{
    public string ContentHash { get; } = TakeoverValues.Hash(TakeoverValues.Write(Data));
}

/// <summary>UC-T-01: reads a source into the staging area. The uploaded file itself is never stored.</summary>
public sealed class TakeoverImport(VereinsDb db, IOptions<ClubOptions> club, ICurrentActor actor, TimeProvider clock)
{
    private const int PreviewRows = 20;
    private const int MaxNotes = 50;
    public const int MaxStagedRows = 5000;

    private DateOnly Today => ClubTime.Today(clock);

    public async Task<Guid> CreateSourceAsync(TakeoverSourceKind kind, string? name, CancellationToken ct = default)
    {
        var n = name?.Trim() ?? "";
        if (n.Length is 0 or > 100) throw new DomainException("Bitte gib der Quelle einen Namen (höchstens 100 Zeichen).");
        if (!Enum.IsDefined(kind) || kind == TakeoverSourceKind.Completion) throw new DomainException("Diese Art von Quelle kann nicht angelegt werden.");
        return await TakeoverModel.LockedAsync(db, async () =>
        {
            if ((await db.TakeoverSources.Select(s => s.Name).ToListAsync(ct)).Contains(n, StringComparer.OrdinalIgnoreCase))
                throw new DomainException("Es gibt schon eine Quelle mit diesem Namen. Eine neue Datei derselben Liste importierst du dort.");
            var source = new TakeoverSource { Kind = kind, Name = n, CreatedAt = clock.GetUtcNow(), CreatedBy = actor.Name };
            db.TakeoverSources.Add(source);
            return source.Id;
        }, ct);
    }

    public async Task<ImportPreview> PreviewAsync(Guid sourceId, byte[] file, ImportLayout? layout, CancellationToken ct = default)
    {
        var source = await FileSourceAsync(sourceId, ct);
        var read = Read(source, file, layout);
        var plan = Plan(read.Rows, await RowsAsync(sourceId, ct));
        return new(read.Content.Format, read.Content.Sheets, read.Layout, read.Columns, read.Hidden, read.Forgotten, plan.Counts,
            Preview(plan), Notes(read.Notes));
    }

    public Task<ImportResultDto> ImportAsync(Guid sourceId, byte[] file, ImportLayout? layout, CancellationToken ct = default) => TakeoverModel.LockedAsync(db, async () =>
    {
        var source = await FileSourceAsync(sourceId, ct);
        var read = Read(source, file, layout);
        if (read.Rows.Count == 0) throw new DomainException("Mit dieser Zuordnung enthält keine Zeile verwertbare Daten.");
        source.Layout = System.Text.Json.JsonSerializer.Serialize(read.Layout, TakeoverValues.Json);
        return new ImportResultDto(await StoreAsync(source, read.Rows, ct), Notes(read.Notes));
    }, ct);

    /// <summary>Payers of bank credits that are already in the app and belong to no claim or application yet.</summary>
    public async Task<ImportPreview> PreviewBankAsync(Guid sourceId, BankImportInput input, CancellationToken ct = default)
    {
        await BankSourceAsync(sourceId, ct);
        var plan = Plan(await PayersAsync(input, ct), await RowsAsync(sourceId, ct));
        return new("bank", [], new(null, null, null), [], [], [], plan.Counts, Preview(plan), []);
    }

    public Task<ImportResultDto> ImportBankAsync(Guid sourceId, BankImportInput input, CancellationToken ct = default) => TakeoverModel.LockedAsync(db, async () =>
    {
        var source = await BankSourceAsync(sourceId, ct);
        var rows = await PayersAsync(input, ct);
        if (rows.Count == 0) throw new DomainException("Mit dieser Auswahl gibt es keine Zahlungen ohne Zuordnung.");
        return new ImportResultDto(await StoreAsync(source, rows, ct), []);
    }, ct);

    private async Task<TakeoverSource> FileSourceAsync(Guid id, CancellationToken ct)
    {
        var source = await db.TakeoverSources.FindAsync([id], ct) ?? throw new DomainException("Quelle nicht gefunden.");
        return source.Kind == TakeoverSourceKind.Completion ? throw new DomainException("In diese Quelle kann nichts importiert werden.") : source;
    }

    private async Task<TakeoverSource> BankSourceAsync(Guid id, CancellationToken ct) =>
        await FileSourceAsync(id, ct) is { Kind: TakeoverSourceKind.BankStatement } s ? s : throw new DomainException("Das geht nur mit einer Quelle der Art „Kontoauszug“.");

    private Task<List<TakeoverRow>> RowsAsync(Guid sourceId, CancellationToken ct) => db.TakeoverRows.Where(r => r.SourceId == sourceId).ToListAsync(ct);

    private async Task<List<StagedRow>> PayersAsync(BankImportInput input, CancellationToken ct)
    {
        var amounts = input.Amounts ?? [];
        var credits = await db.BankTransactions.AsNoTracking().Where(BankCredits.Unassigned)
            .Where(t => t.CounterpartyName != null && (input.From == null || t.BookingDate >= input.From) && (input.To == null || t.BookingDate <= input.To))
            .Where(t => amounts.Count == 0 || amounts.Contains(t.Amount)).ToListAsync(ct);
        return Payers(credits.Select(t => (t.CounterpartyName!, t.CounterpartyIban, t.BookingDate, t.Amount)));
    }

    /// <summary>One row per payer with the latest payment. The IBAN is only part of the hashed key.</summary>
    private static List<StagedRow> Payers(IEnumerable<(string Name, string? Iban, DateOnly Date, decimal Amount)> credits) => credits
        .Where(c => c.Name.Trim().Length > 0)
        .GroupBy(c => c.Iban is { Length: > 0 } iban ? "iban:" + iban : "name:" + string.Join(' ', TakeoverValues.NameWords(c.Name)))
        .Select((g, i) =>
        {
            var last = g.OrderBy(c => c.Date).ThenBy(c => c.Amount).Last();
            var name = last.Name.Trim();
            return new StagedRow(i + 1, g.Key, "name:" + string.Join(' ', TakeoverValues.NameWords(name)), new()
            {
                [TakeoverField.DisplayName] = name.Length <= 100 ? name : name[..100],
                [TakeoverField.LastPaymentOn] = last.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                [TakeoverField.LastPaymentAmount] = last.Amount.ToString("0.00", CultureInfo.InvariantCulture),
            });
        }).ToList();

    private sealed record ReadFile(TabularContent Content, ImportLayout Layout, List<ColumnDto> Columns, List<string> Hidden, List<string> Forgotten,
        List<StagedRow> Rows, List<string> Notes);

    private ReadFile Read(TakeoverSource source, byte[] file, ImportLayout? requested)
    {
        var remembered = source.Layout == "" ? null : System.Text.Json.JsonSerializer.Deserialize<ImportLayout>(source.Layout, TakeoverValues.Json);
        // The encoding and delimiter belong to one file; only sheet and header row are worth remembering, and only if they fit.
        var content = requested?.File is { } options ? TabularFile.Read(file, options) : ReadRemembered(file, remembered?.File);
        // A plain list of names has no heading; the first person must not be taken for one.
        if (source.Kind == TakeoverSourceKind.ChatGroup && (requested?.File ?? remembered?.File)?.HeaderRow is null && content.Headers.Count == 1 && !TakeoverColumns.IsKnown(content.Headers[0]))
            content = TabularFile.Read(file, content.Options with { HeaderRow = 0 });
        var index = content.Headers.Select((h, i) => (h, i)).ToDictionary(x => x.h, x => x.i, StringComparer.OrdinalIgnoreCase);
        var hidden = index.Where(x => TakeoverColumns.IsSecret(content, x.Value)).Select(x => x.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var offered = content.Headers.Where(h => !hidden.Contains(h)).ToList();

        var wanted = requested?.Columns is { } columns ? requested with { Columns = new(columns, StringComparer.OrdinalIgnoreCase) }
            : remembered?.Columns is { } known && known.Keys.Any(index.ContainsKey) ? remembered
            : new ImportLayout(TakeoverColumns.Suggest(source.Kind, offered), null, null);
        var key = string.IsNullOrWhiteSpace(wanted.KeyColumn) ? null : wanted.KeyColumn;
        if (requested?.Columns is not null)
        {
            if (wanted.Columns!.Keys.Append(key).OfType<string>().FirstOrDefault(hidden.Contains) is { } secret)
                throw new DomainException($"Die Spalte „{secret}“ sieht nach Passwörtern aus und wird nicht übernommen.");
            if (wanted.Columns.Keys.Append(key).OfType<string>().FirstOrDefault(c => !index.ContainsKey(c)) is { } unknown)
                throw new DomainException($"Die Spalte „{unknown}“ gibt es in dieser Datei nicht.");
            if (wanted.Columns.Values.Any(f => !Enum.IsDefined(f))) throw new DomainException("Unbekanntes Feld in der Zuordnung.");
            if (wanted.Columns.Values.GroupBy(f => f).FirstOrDefault(g => g.Count() > 1) is { } twice)
                throw new DomainException($"„{TakeoverValues.Label(twice.Key)}“ ist mehreren Spalten zugeordnet.");
        }
        var forgotten = wanted.Columns!.Keys.Append(key).OfType<string>().Where(c => !index.ContainsKey(c)).Distinct().ToList();
        var mapping = wanted.Columns.Where(c => index.ContainsKey(c.Key) && !hidden.Contains(c.Key))
            .ToDictionary(c => content.Headers[index[c.Key]], c => c.Value);
        if (key is not null && (!index.ContainsKey(key) || hidden.Contains(key))) key = null;

        var notes = content.Notes.ToList();
        var rows = new List<StagedRow>();
        foreach (var r in content.Rows)
        {
            var data = new Dictionary<TakeoverField, string>();
            // Split columns last: a column of its own for a part wins.
            foreach (var (column, field) in mapping.OrderBy(m => m.Value))
            {
                var cleaned = TakeoverValues.Clean(field, r[index[column]], club.Value, Today, out var problem);
                foreach (var (f, value) in cleaned) data.TryAdd(f, value);
                if (problem is not null) notes.Add($"Zeile {r.Line}: „{column}“ {problem} und bleibt leer.");
            }
            if (data.Count == 0 || data.Keys.All(f => f is TakeoverField.Role or TakeoverField.RegisteredOn or TakeoverField.LastPaymentOn or TakeoverField.LastPaymentAmount)) continue;
            var natural = NaturalKey(data);
            rows.Add(new(r.Line, key is not null && r[index[key]].Length > 0 ? "key:" + r[index[key]] : natural, natural, data));
        }
        if (source.Kind == TakeoverSourceKind.BankStatement) rows = LatestPerPayer(rows);
        var twins = rows.GroupBy(r => (r.Key, r.ContentHash)).Where(g => g.Count() > 1).ToList();
        if (twins.Count > 0)
        {
            notes.Add($"{twins.Sum(g => g.Count() - 1)} Zeilen kommen mehrfach gleich vor und zählen einmal.");
            rows = rows.DistinctBy(r => (r.Key, r.ContentHash)).ToList();
        }
        return new(content, new(mapping, key, content.Options),
            offered.Select(h => new ColumnDto(h, content.Rows.Select(r => r[index[h]]).Where(v => v.Length > 0).Distinct().Take(3).Select(v => v.Length > 60 ? v[..60] + "…" : v).ToList())).ToList(),
            content.Headers.Where(hidden.Contains).ToList(), forgotten, rows, notes);
    }

    private static TabularContent ReadRemembered(byte[] file, TabularOptions? remembered)
    {
        if (remembered is null) return TabularFile.Read(file, new());
        try { return TabularFile.Read(file, new(remembered.Sheet, remembered.HeaderRow)); }
        catch (DomainException) { return TabularFile.Read(file, new()); }
    }

    /// <summary>Bank lines: credits only, and one row per payer with the latest payment.</summary>
    private static List<StagedRow> LatestPerPayer(List<StagedRow> rows) => rows
        .Where(r => !r.Data.GetValueOrDefault(TakeoverField.LastPaymentAmount, "").StartsWith('-'))
        .GroupBy(r => r.Key).Select(g => g.OrderBy(r => r.Data.GetValueOrDefault(TakeoverField.LastPaymentOn, ""), StringComparer.Ordinal).Last()).ToList();

    /// <summary>The key without a key column: login, else the name, else the contact data.</summary>
    private static string NaturalKey(Dictionary<TakeoverField, string> d)
    {
        if (d.TryGetValue(TakeoverField.Username, out var login)) return "login:" + login.ToLowerInvariant();
        var name = string.Join(' ', TakeoverValues.NameWords($"{d.GetValueOrDefault(TakeoverField.LastName)} {d.GetValueOrDefault(TakeoverField.FirstName)}"));
        if (name != "") return "name:" + name;
        foreach (var f in new[] { TakeoverField.DisplayName, TakeoverField.Email, TakeoverField.Phone, TakeoverField.CallSign })
            if (d.TryGetValue(f, out var v)) return $"{f}:{TakeoverValues.Key(f, v).ToLowerInvariant()}";
        return "row:" + TakeoverValues.Write(d);
    }

    private static List<string> Notes(List<string> notes) =>
        notes.Count <= MaxNotes ? notes : [.. notes.Take(MaxNotes), $"… und {notes.Count - MaxNotes} weitere Hinweise."];

    private RowPreviewDto[] Preview(ImportPlan plan) => plan.Pairs.OrderBy(p => p.Row.Line).Take(PreviewRows)
        .Select(p => new RowPreviewDto(p.Row.Line,
            p.Row.Data.OrderBy(d => d.Key).Select(d => new FieldValueDto(d.Key, TakeoverValues.Display(d.Key, d.Value, club.Value))).ToList(), p.Effect)).ToArray();

    // Comparison with the stored rows

    public sealed record ImportPair(StagedRow Row, TakeoverRow? Known)
    {
        public string Effect => Known is null ? "New" : Known.Data == "{}" ? "Done" : Known.ContentHash == Row.ContentHash ? "Unchanged" : "Updated";
    }

    public sealed record ImportPlan(List<ImportPair> Pairs, List<TakeoverRow> Missing)
    {
        public ImportCounts Counts => new(Pairs.Count, Pairs.Count(p => p.Effect == "New"), Pairs.Count(p => p.Effect == "Updated"),
            Pairs.Count(p => p.Effect == "Unchanged"), Missing.Count(r => r.Data != "{}"), Pairs.Count(p => p.Effect == "Done"));
    }

    /// <summary>
    /// Stores rows that a person typed or confirmed from a picture (UC-T-05), cleaned like the cells of a file. A picture shows
    /// a part of a list, so it only adds rows (<see cref="PlanAdditions"/>). The caller holds the lock of the takeover and
    /// saves. The Präsidium-checked values are the only ones that get here.
    /// </summary>
    internal async Task<ImportCounts> StageRowsAsync(Guid sourceId, IEnumerable<Dictionary<TakeoverField, string>> values, CancellationToken ct)
    {
        var source = await FileSourceAsync(sourceId, ct);
        var rows = new List<StagedRow>();
        var line = 0;
        foreach (var v in values)
        {
            line++;
            var data = new Dictionary<TakeoverField, string>();
            foreach (var (field, raw) in v.OrderBy(x => x.Key))
                foreach (var (f, value) in TakeoverValues.Clean(field, raw ?? "", club.Value, Today, out _)) data.TryAdd(f, value);
            if (data.Count == 0) continue;
            var natural = NaturalKey(data);
            rows.Add(new(line, natural, natural, data));
        }
        rows = rows.DistinctBy(r => (r.Key, r.ContentHash)).ToList();
        if (rows.Count == 0) throw new DomainException("Keine Zeile enthält verwertbare Daten.");
        return await StoreAsync(source, rows, ct, addOnly: true);
    }

    private static string KeyHash(Guid sourceId, string key) => TakeoverValues.Hash(sourceId.ToString("N"), key);

    /// <summary>
    /// Finds the stored row of every row in the file: by key, then by the natural key (the key column may have changed).
    /// Several rows with one key, e.g. father and son of the same name, are told apart by their content; what stays
    /// unclear becomes a new row, so that the data of two persons is never mixed.
    /// </summary>
    public static ImportPlan Plan(List<StagedRow> rows, List<TakeoverRow> stored)
    {
        if (rows.Count == 0) return new([], stored);
        var result = new Dictionary<StagedRow, TakeoverRow?>(ReferenceEqualityComparer.Instance);
        var open = rows.ToList();
        var free = stored.ToList();
        void Pair(StagedRow row, TakeoverRow known)
        {
            result[row] = known;
            open.Remove(row);
            free.Remove(known);
        }
        void Match(Func<StagedRow, string> rowKey, Func<TakeoverRow, string> storedKey, Func<StagedRow, bool> byName)
        {
            var known = free.ToLookup(storedKey);
            foreach (var group in open.GroupBy(rowKey).ToList())
            {
                var (incoming, candidates) = (group.ToList(), known[group.Key].ToList());
                if (candidates.Count == 0) continue;
                if (incoming.Count == 1 && candidates.Count == 1)
                {
                    if (!OtherPerson(byName(incoming[0]), incoming[0], candidates[0])) Pair(incoming[0], candidates[0]);
                    continue;
                }
                foreach (var row in incoming.ToList())
                    if (candidates.FirstOrDefault(c => c.ContentHash == row.ContentHash) is { } same)
                    {
                        Pair(row, same);
                        incoming.Remove(row);
                        candidates.Remove(same);
                    }
                var scored = (from row in incoming
                              from c in candidates
                              let score = Similarity(row.Data, TakeoverValues.Read(c.Data))
                              where score > 0
                              orderby score descending
                              select (row, c)).ToList();
                foreach (var (row, c) in scored)
                    if (open.Contains(row) && free.Contains(c)) Pair(row, c);
                // Nothing is known about finished persons any more. If no more rows are left than finished persons, they are these.
                var (left, rest) = (incoming.Where(open.Contains).ToList(), candidates.Where(free.Contains).ToList());
                if (left.Count <= rest.Count && rest.All(c => c.Data == "{}"))
                    foreach (var (row, c) in left.Zip(rest)) Pair(row, c);
            }
        }
        if (stored.Count > 0)
        {
            var source = stored[0].SourceId;
            Match(r => KeyHash(source, r.Key), r => r.KeyHash, r => IsName(r.Key));
            Match(r => KeyHash(source, r.NaturalKey), r => r.NaturalKeyHash, r => IsName(r.NaturalKey));
            static bool IsName(string key) => key.StartsWith("name:", StringComparison.Ordinal);
        }
        return new(rows.Select(r => new ImportPair(r, result.GetValueOrDefault(r))).ToList(), free);
    }

    /// <summary>
    /// The plan for a picture: a row with exactly the content of a stored one is that row, every other row is new. An equal
    /// name alone may be father and son, so it only leads to a duplicate suggestion. Nothing is updated and nothing is missing.
    /// </summary>
    public static ImportPlan PlanAdditions(List<StagedRow> rows, List<TakeoverRow> stored)
    {
        // Nothing is known about finished persons any more, so no row can be recognised as one of them.
        var known = stored.Where(r => r.Data != "{}").ToLookup(r => r.ContentHash);
        return new(rows.Select(r => new ImportPair(r, known[r.ContentHash].FirstOrDefault())).ToList(), []);
    }

    /// <summary>Only the name is equal, and the birth dates differ: e.g. the son joined and the father is not in the list any more.</summary>
    private static bool OtherPerson(bool byName, StagedRow row, TakeoverRow known)
    {
        if (!byName || known.Data == "{}") return false;
        var stored = TakeoverValues.Read(known.Data);
        return row.Data.TryGetValue(TakeoverField.BirthDate, out var a) && stored.TryGetValue(TakeoverField.BirthDate, out var b) && a != b && Similarity(row.Data, stored) == 0;
    }

    /// <summary>Number of equal values that say something about the person; the name is equal anyway.</summary>
    private static int Similarity(Dictionary<TakeoverField, string> a, Dictionary<TakeoverField, string> b) =>
        new[] { TakeoverField.Email, TakeoverField.Phone, TakeoverField.CallSign, TakeoverField.BirthDate, TakeoverField.Street, TakeoverField.EntryDate }
            .Count(f => a.TryGetValue(f, out var x) && b.TryGetValue(f, out var y) && TakeoverValues.Key(f, x) == TakeoverValues.Key(f, y));

    /// <summary>
    /// Rows missing in the new file stay, marked with <see cref="TakeoverRow.MissingSince"/>: whether somebody left or the
    /// list is incomplete is for a person to decide.
    /// </summary>
    /// <param name="addOnly">The rows are a part of the source, not all of it: stored rows stay exactly as they are.</param>
    private async Task<ImportCounts> StoreAsync(TakeoverSource source, List<StagedRow> rows, CancellationToken ct, bool addOnly = false)
    {
        var now = clock.GetUtcNow();
        var stored = await RowsAsync(source.Id, ct);
        var plan = addOnly ? PlanAdditions(rows, stored) : Plan(rows, stored);
        // Counted now: the rows are changed below, and would then look unchanged.
        var counts = plan.Counts;
        if (await db.TakeoverRows.CountAsync(ct) + counts.New > MaxStagedRows)
            throw new DomainException($"Im Arbeitsbereich sind höchstens {MaxStagedRows} Zeilen möglich. Bitte prüfe, ob die Quelle die richtige ist.");
        foreach (var (row, known) in plan.Pairs)
        {
            if (addOnly && known is not null) continue;
            var target = known;
            if (target is null)
            {
                var person = new TakeoverPerson { CreatedAt = now };
                db.TakeoverPersons.Add(person);
                db.TakeoverRows.Add(target = new TakeoverRow { SourceId = source.Id, PersonId = person.Id });
            }
            target.KeyHash = KeyHash(source.Id, row.Key);
            target.NaturalKeyHash = KeyHash(source.Id, row.NaturalKey);
            target.MissingSince = null;
            // Nothing comes back for persons who were taken over or deleted as "not a member".
            if (known is not null && (known.Data == "{}" || known.ContentHash == row.ContentHash)) continue;
            target.ContentHash = row.ContentHash;
            target.Data = TakeoverValues.Write(row.Data);
            target.ImportedAt = now;
        }
        foreach (var row in plan.Missing) row.MissingSince ??= now;
        source.LastImportAt = now;
        source.LastImportBy = actor.Name;
        return counts;
    }
}
