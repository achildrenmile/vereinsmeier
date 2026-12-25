using System.IO.Compression;
using System.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Takeover;

namespace Vereinsmeier.Tests;

/// <summary>Builds small workbooks in memory. All data is invented.</summary>
internal static class Workbooks
{
    public static Cell T(string text) => new() { DataType = CellValues.InlineString, InlineString = new InlineString(new Text(text)) };
    public static Cell N(string number, uint style = 0) => new() { CellValue = new CellValue(number), StyleIndex = style };

    /// <summary>Style 1 is a built-in date format, style 2 an own one, style 3 a number with five digits.</summary>
    public static byte[] Create(IEnumerable<Cell[]> rows, Action<WorksheetPart>? more = null)
    {
        using var ms = new MemoryStream();
        using (var doc = SpreadsheetDocument.Create(ms, SpreadsheetDocumentType.Workbook))
        {
            var workbook = doc.AddWorkbookPart();
            var styles = workbook.AddNewPart<WorkbookStylesPart>();
            styles.Stylesheet = new Stylesheet(
                new NumberingFormats(new NumberingFormat { NumberFormatId = 170, FormatCode = "dd\\.mm\\.yyyy" }, new NumberingFormat { NumberFormatId = 171, FormatCode = "00000" }),
                new Fonts(new Font()), new Fills(new Fill()), new Borders(new Border()), new CellStyleFormats(new CellFormat()),
                new CellFormats(new CellFormat(), new CellFormat { NumberFormatId = 14 }, new CellFormat { NumberFormatId = 170 }, new CellFormat { NumberFormatId = 171 }));
            var sheet = workbook.AddNewPart<WorksheetPart>();
            sheet.Worksheet = new Worksheet(new SheetData(rows.Select(r => new Row(r.Cast<OpenXmlElement>()))));
            more?.Invoke(sheet);
            workbook.Workbook = new Workbook(new Sheets(new Sheet { Name = "Mitglieder", SheetId = 1, Id = workbook.GetIdOfPart(sheet) }));
        }
        return ms.ToArray();
    }

    public static byte[] WithEntry(byte[] zip, string name, Func<string?, string> content)
    {
        using var ms = new MemoryStream();
        ms.Write(zip);
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Update, true))
        {
            string? old = null;
            if (archive.GetEntry(name) is { } entry)
            {
                using (var r = new StreamReader(entry.Open())) old = r.ReadToEnd();
                entry.Delete();
            }
            using var w = new StreamWriter(archive.CreateEntry(name).Open());
            w.Write(content(old));
        }
        return ms.ToArray();
    }
}

public class TakeoverFileTests
{
    private static readonly DateOnly Today = new(2026, 12, 12);
    private static readonly ClubOptions Club = new();

    private static TabularContent Csv(string text, Encoding? e = null) => TabularFile.Read((e ?? Encoding.UTF8).GetBytes(text), new());

    static TakeoverFileTests() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    [Theory]
    [InlineData(";"), InlineData(","), InlineData("\t"), InlineData("|")]
    public void Delimiter_is_detected_and_quotes_are_respected(string d)
    {
        var c = Csv($"Name{d}Ort{d}Notiz\r\n\"Muster{d} Anna\"{d}Villach{d}\"zwei\nZeilen \"\"ja\"\"\"\r\nBerger Max{d}Graz{d}\r\n");
        Assert.Equal(["Name", "Ort", "Notiz"], c.Headers);
        Assert.Equal($"Muster{d} Anna".Replace("\t", "\t"), c.Rows[0][0]);
        Assert.Equal("zwei\nZeilen \"ja\"", c.Rows[0][2]);
        Assert.Equal(2, c.Rows.Count);
    }

    [Fact]
    public void Encoding_is_detected()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        const string text = "Vorname;Straße\nJürgen;Örtlgasse 1\n";
        foreach (var (e, name) in new[] { (Encoding.GetEncoding(1252), "windows-1252"), (new UTF8Encoding(false), "utf-8") })
        {
            var c = Csv(text, e);
            Assert.Equal(("Straße", "Jürgen", "Örtlgasse 1", name), (c.Headers[1], c.Rows[0][0], c.Rows[0][1], c.Options.Encoding));
        }
        var utf16 = TabularFile.Read([.. Encoding.Unicode.Preamble, .. Encoding.Unicode.GetBytes(text)], new());
        Assert.Equal("Jürgen", utf16.Rows[0][0]);
        var bom = TabularFile.Read([.. Encoding.UTF8.Preamble, .. Encoding.UTF8.GetBytes(text)], new());
        Assert.Equal("Vorname", bom.Headers[0]);
        Assert.Throws<DomainException>(() => TabularFile.Read(Encoding.UTF8.GetBytes(text), new(Encoding: "kein-encoding")));
    }

    [Fact]
    public void Title_lines_above_the_header_are_skipped_and_columns_get_unique_names()
    {
        var c = Csv("Mitgliederliste 2026;;\n\nName;Name;\nA;B;C\n");
        Assert.Equal(["Name", "Name (2)", "Spalte 3"], c.Headers);
        Assert.Equal("C", c.Rows.Single()[2]);
        Assert.Equal(["Spalte 1"], TabularFile.Read("Anna\nBert\n"u8.ToArray(), new(HeaderRow: 0)).Headers);
    }

    [Fact]
    public void Limits()
    {
        Assert.Contains("5 MB", Assert.Throws<DomainException>(() => TabularFile.Read(new byte[TabularFile.MaxBytes + 1], new())).Message);
        Assert.Contains("Zeilen", Assert.Throws<DomainException>(() => Csv("Name;Ort\n" + string.Concat(Enumerable.Repeat("A;B\n", 2001)))).Message);
        Assert.Contains("Spalten", Assert.Throws<DomainException>(() => Csv(string.Join(';', Enumerable.Range(0, 101)) + "\n")).Message);
        Assert.Throws<DomainException>(() => TabularFile.Read([], new()));
        Assert.Throws<DomainException>(() => TabularFile.Read([0xD0, 0xCF, 0x11, 0xE0, 1, 2], new()));
        Assert.Throws<DomainException>(() => TabularFile.Read([0x89, (byte)'P', 0, 0], new()));
        Assert.Equal(TabularFile.MaxCellLength, Csv("Name;Ort\n" + new string('x', 900) + ";B\n").Rows[0][0].Length);
    }

    [Fact]
    public void Workbook_with_dates_numbers_and_formulas()
    {
        var formula = new Cell { CellFormula = new CellFormula("A1&\"x\""), CellValue = new CellValue("Ergebnis"), DataType = CellValues.String };
        var external = new Cell { CellFormula = new CellFormula("[1]Tabelle1!A1"), CellValue = new CellValue("fremd"), DataType = CellValues.String };
        var c = TabularFile.Read(Workbooks.Create(
        [
            [Workbooks.T("Name"), Workbooks.T("Geburt"), Workbooks.T("Eintritt"), Workbooks.T("Telefon"), Workbooks.T("F"), Workbooks.T("E")],
            [Workbooks.T("Anna"), Workbooks.N("31048", 1), Workbooks.N("45292.5", 2), Workbooks.N("4.36601234567E11"), formula, external],
        ]), new());
        Assert.Equal(("xlsx", "Mitglieder"), (c.Format, c.Sheets.Single()));
        Assert.Equal(["Anna", "1985-01-01", "2024-01-01", "436601234567", "Ergebnis", ""], c.Rows.Single().Cells);
        Assert.Equal(2, c.Notes.Count);
    }

    [Fact]
    public void Damaged_hyperlink_does_not_stop_the_import()
    {
        var file = Workbooks.Create([[Workbooks.T("Name"), Workbooks.T("Mail")], [Workbooks.T("Anna"), Workbooks.T("anna@example.org")]]);
        file = Workbooks.WithEntry(file, "xl/worksheets/_rels/" + SheetFile(file) + ".rels", _ =>
            """<?xml version="1.0" encoding="UTF-8"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="r9" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/hyperlink" Target="mailto:anna@@example.org, x@ y" TargetMode="External"/></Relationships>""");
        Assert.Equal("Anna", TabularFile.Read(file, new()).Rows.Single()[0]);

        static string SheetFile(byte[] zip)
        {
            using var a = new ZipArchive(new MemoryStream(zip));
            return a.Entries.Single(e => e.FullName.StartsWith("xl/worksheets/", StringComparison.Ordinal)).Name;
        }
    }

    [Fact]
    public void Zip_bombs_and_other_archives_are_refused()
    {
        var bomb = Workbooks.WithEntry(Workbooks.Create([[Workbooks.T("A")]]), "xl/media/x.bin", _ => new string('0', 26 * 1024 * 1024));
        Assert.True(bomb.Length < TabularFile.MaxBytes);
        Assert.Contains("entpackt", Assert.Throws<DomainException>(() => TabularFile.Read(bomb, new())).Message);

        using var ms = new MemoryStream();
        using (var a = new ZipArchive(ms, ZipArchiveMode.Create, true)) a.CreateEntry("a.txt");
        Assert.Throws<DomainException>(() => TabularFile.Read(ms.ToArray(), new()));
        Assert.Throws<DomainException>(() => TabularFile.Read("PK garbage"u8.ToArray(), new()));
    }

    [Fact]
    public void Xml_entities_are_not_expanded()
    {
        var file = Workbooks.Create([[Workbooks.T("Name"), Workbooks.T("Ort")], [Workbooks.T("Anna"), Workbooks.T("Graz")]]);
        string sheet;
        using (var a = new ZipArchive(new MemoryStream(file))) sheet = a.Entries.Single(e => e.FullName.StartsWith("xl/worksheets/", StringComparison.Ordinal)).FullName;
        file = Workbooks.WithEntry(file, sheet, old => """<!DOCTYPE x [<!ENTITY e "eeee">]>""" + old![(old!.IndexOf("?>", StringComparison.Ordinal) + 2)..].Replace("Anna", "&e;"));
        Assert.Throws<DomainException>(() => TabularFile.Read(file, new()));
    }

    [Fact]
    public void Password_columns_are_recognised_by_name_and_by_value()
    {
        var c = Csv("login,user_pass,daten,x1,email\nanna,abc,$P$Babcdefghijklmnop1234567890ab,5f4dcc3b5aa765d61d8327deb882cf99,anna@example.org\n");
        Assert.Equal([false, true, true, true, false], Enumerable.Range(0, 5).Select(i => TakeoverColumns.IsSecret(c, i)));
        Assert.True(TakeoverColumns.IsSecret(Csv("a,b\n$2y$10$abcdefghijklmnopqrstuv,1\n"), 0));
        Assert.True(TakeoverColumns.IsSecret(Csv("a,b\n$wp$2y$10$abcdefghijklmnopqrstuv,1\n"), 0));
    }

    [Fact]
    public void Mapping_is_suggested()
    {
        Assert.Equal(new Dictionary<string, TakeoverField>
        {
            ["user_login"] = TakeoverField.Username, ["user_email"] = TakeoverField.Email, ["first_name"] = TakeoverField.FirstName, ["last_name"] = TakeoverField.LastName,
            ["display_name"] = TakeoverField.DisplayName, ["role"] = TakeoverField.Role, ["user_registered"] = TakeoverField.RegisteredOn,
        }, TakeoverColumns.Suggest(TakeoverSourceKind.WebsiteAccounts, ["user_login", "user_email", "first_name", "last_name", "display_name", "role", "user_registered", "other"]));
        Assert.Equal(TakeoverField.DisplayName, TakeoverColumns.Suggest(TakeoverSourceKind.ChatGroup, ["Wer"])["Wer"]);
        Assert.Equal(TakeoverField.BirthDate, TakeoverColumns.Suggest(TakeoverSourceKind.MemberList, ["Geb.Datum"])["Geb.Datum"]);
    }

    [Theory]
    [InlineData("0660 / 123 45 67", "+436601234567")]
    [InlineData("+43 (0)660 1234567", "+436601234567")]
    [InlineData("0043 660 1234567", "+436601234567")]
    [InlineData("436601234567", "+436601234567")]
    [InlineData("6601234567", "+436601234567")]
    [InlineData("04242 12345", "+43424212345")]
    [InlineData("+49 151 23456789", "+4915123456789")]
    [InlineData("12345", null)]
    [InlineData("keine", null)]
    public void Phone_to_e164(string input, string? expected) => Assert.Equal(expected, TakeoverValues.Phone(input));

    [Theory]
    [InlineData("1.2.1985", "1985-02-01")]
    [InlineData("01.02.85", "1985-02-01")]
    [InlineData("1.2.26", "2026-02-01")]
    [InlineData("31048", "1985-01-01")]
    [InlineData("1985", null)]
    [InlineData("3. März 1990", "1990-03-03")]
    [InlineData("2024-05-06 17:18:19", "2024-05-06")]
    [InlineData("31.02.2000", null)]
    public void Dates(string input, string? expected) => Assert.Equal(expected, TakeoverValues.Date(input, Today)?.ToString("yyyy-MM-dd"));

    [Fact]
    public void Values_are_cleaned_into_fields()
    {
        Dictionary<TakeoverField, string> Clean(TakeoverField f, string v) => TakeoverValues.Clean(f, v, Club, Today, out _);
        Assert.Equal(("Anna Maria", "Muster"), (Clean(TakeoverField.FullNameFirstLast, "Anna Maria Muster")[TakeoverField.FirstName], Clean(TakeoverField.FullNameFirstLast, "Anna Maria Muster")[TakeoverField.LastName]));
        Assert.Equal("Anna", Clean(TakeoverField.FullNameFirstLast, "Muster, Anna")[TakeoverField.FirstName]);
        Assert.Equal("Muster", Clean(TakeoverField.FullNameLastFirst, "Muster Anna Maria")[TakeoverField.LastName]);
        var address = Clean(TakeoverField.Address, "Testweg 1/2, A-9500 Villach");
        Assert.Equal(("Testweg 1/2", "9500", "Villach"), (address[TakeoverField.Street], address[TakeoverField.PostalCode], address[TakeoverField.City]));
        Assert.Empty(TakeoverValues.Clean(TakeoverField.EntryDate, "1.1.2030", Club, Today, out var problem));
        Assert.NotNull(problem);
        Assert.Empty(Clean(TakeoverField.Email, "anna at example"));
        Assert.Equal("anna@example.org", Clean(TakeoverField.Email, " Anna@Example.org ")[TakeoverField.Email]);
        Assert.Equal(["OE8XYZ"], TakeoverValues.CallSignsIn("Anna (OE8XYZ/P)"));
    }

    [Theory]
    [InlineData("Anna Müller", "Mueller Anna", true)]
    [InlineData("Anna M.", "Anna Muster", true)]
    [InlineData("Anna Mustr", "Anna Muster", true)]
    [InlineData("Anna Maria Muster", "Anna Muster", true)]
    [InlineData("Anna", "Anna Muster", false)]
    [InlineData("Anna Muster", "Bert Muster", false)]
    [InlineData("A. M.", "Anna Muster", false)]
    public void Similar_names(string a, string b, bool similar) => Assert.Equal(similar, TakeoverMatching.SimilarNames(TakeoverValues.NameWords(a), TakeoverValues.NameWords(b)));

    private static StagedRow Staged(string key, params (TakeoverField, string)[] d) => new(1, key, key, d.ToDictionary(x => x.Item1, x => x.Item2));

    private static TakeoverRow Stored(Guid source, StagedRow r) => new()
    {
        SourceId = source, KeyHash = TakeoverValues.Hash(source.ToString("N"), r.Key), NaturalKeyHash = TakeoverValues.Hash(source.ToString("N"), r.NaturalKey),
        ContentHash = r.ContentHash, Data = TakeoverValues.Write(r.Data),
    };

    [Fact]
    public void Two_people_with_one_name_are_not_mixed_up_on_reimport()
    {
        var source = Guid.NewGuid();
        var father = Staged("name:muster max", (TakeoverField.LastName, "Muster"), (TakeoverField.Email, "alt@example.org"));
        var son = Staged("name:muster max", (TakeoverField.LastName, "Muster"), (TakeoverField.Email, "jung@example.org"));
        var stored = new List<TakeoverRow> { Stored(source, father), Stored(source, son) };
        // The son's city was added and the order changed.
        var sonNow = Staged("name:muster max", (TakeoverField.LastName, "Muster"), (TakeoverField.Email, "jung@example.org"), (TakeoverField.City, "Graz"));
        var plan = TakeoverImport.Plan([sonNow, father], stored);
        Assert.Same(stored[1], plan.Pairs[0].Known);
        Assert.Same(stored[0], plan.Pairs[1].Known);
        Assert.Equal(new ImportCounts(2, 0, 1, 1, 0, 0), plan.Counts);
        // Nothing in common except the name: a new row instead of a guess.
        var stranger = Staged("name:muster max", (TakeoverField.LastName, "Muster"), (TakeoverField.Email, "neu@example.org"));
        Assert.Equal((1, 2), (TakeoverImport.Plan([stranger, father, sonNow], stored).Counts.New, TakeoverImport.Plan([stranger, father, sonNow], stored).Pairs.Count(p => p.Known is not null)));
    }

    [Fact]
    public void Formulas_with_table_references_keep_their_result()
    {
        static Cell F(string formula) => new() { CellFormula = new CellFormula(formula), CellValue = new CellValue("Ergebnis"), DataType = CellValues.String };
        var c = TabularFile.Read(Workbooks.Create(
        [
            [Workbooks.T("A"), Workbooks.T("B"), Workbooks.T("C"), Workbooks.T("D"), Workbooks.T("E")],
            [F("Tabelle1[[#This Row],[Vorname]]&\" \"&Tabelle1[[#This Row],[2024]]"), F("COUNTA(Tabelle1[Ort])"), F("[1]Tabelle1!A1"), F("VLOOKUP(A2,'[2]Alte Liste'!A:B,2)"), F("'C:\\Liste\\[Alt.xlsx]Blatt 1'!A1")],
        ]), new());
        Assert.Equal(["Ergebnis", "Ergebnis", "", "", ""], Enumerable.Range(0, 5).Select(i => c.Rows.Single()[i]));

        // Excel writes the text of a shared formula only into its first cell.
        static Cell Shared(string text) => new() { CellFormula = new CellFormula(text) { FormulaType = CellFormulaValues.Shared, SharedIndex = 0 }, CellValue = new CellValue("fremd"), DataType = CellValues.String };
        c = TabularFile.Read(Workbooks.Create([[Workbooks.T("A"), Workbooks.T("B")], [Workbooks.T("x"), Shared("[1]Tabelle1!A1")], [Workbooks.T("y"), Shared("")]]), new());
        Assert.All(c.Rows, r => Assert.Equal("", r[1]));
    }

    [Fact]
    public void Leading_zeros_shown_by_the_number_format_are_kept()
    {
        var c = TabularFile.Read(Workbooks.Create([[Workbooks.T("Name"), Workbooks.T("PLZ"), Workbooks.T("PLZ 2")], [Workbooks.T("Anna"), Workbooks.N("1067", 3), Workbooks.N("9500", 3)]]), new());
        Assert.Equal(["Anna", "01067", "09500"], c.Rows.Single().Cells);
    }

    [Fact]
    public void Deeply_nested_xml_is_refused()
    {
        var file = Workbooks.Create([[Workbooks.T("Name"), Workbooks.T("Ort")], [Workbooks.T("Anna"), Workbooks.T("Graz")]]);
        string sheet;
        using (var a = new ZipArchive(new MemoryStream(file))) sheet = a.Entries.Single(e => e.FullName.StartsWith("xl/worksheets/", StringComparison.Ordinal)).FullName;
        const int depth = 200_000;
        var nested = string.Concat(Enumerable.Repeat("<x:is>", depth)) + string.Concat(Enumerable.Repeat("</x:is>", depth));
        file = Workbooks.WithEntry(file, sheet, old => old!.Replace("</x:row>", nested + "</x:row>"));
        Assert.Throws<DomainException>(() => TabularFile.Read(file, new()));
    }

    [Theory]
    [InlineData("Testweg 1/2", "Testweg 12", false)]
    [InlineData("Testweg 1 Top 2", "Testweg 1/2", false)]
    [InlineData("Teststraße 1/2", "Teststr. 1 / 2", true)]
    [InlineData("Testweg 1-3", "Testweg 13", false)]
    [InlineData("Test-Weg 5 a", "Testweg 5a", true)]
    public void Different_house_numbers_are_different_addresses(string a, string b, bool same) => Assert.Equal(same,
        TakeoverValues.Key(TakeoverField.Address, a + "\n9500\nVillach") == TakeoverValues.Key(TakeoverField.Address, b + "\n9500\nVillach"));

    [Fact]
    public void Finished_people_with_one_name_do_not_come_back()
    {
        var source = Guid.NewGuid();
        var father = Staged("name:muster max", (TakeoverField.LastName, "Muster"), (TakeoverField.Email, "alt@example.org"));
        var son = Staged("name:muster max", (TakeoverField.LastName, "Muster"), (TakeoverField.Email, "jung@example.org"));
        var stored = new List<TakeoverRow> { Stored(source, father), Stored(source, son) };
        (stored[0].Data, stored[0].ContentHash) = ("{}", "");
        // The father is finished: he is neither new nor mixed up with the son.
        var plan = TakeoverImport.Plan([father, son], stored);
        Assert.Equal((0, 1, 1), (plan.Counts.New, plan.Counts.Done, plan.Counts.Unchanged));
        Assert.Same(stored[1], plan.Pairs[1].Known);
        (stored[1].Data, stored[1].ContentHash) = ("{}", "");
        Assert.Equal((0, 2), (TakeoverImport.Plan([father, son], stored).Counts.New, TakeoverImport.Plan([father, son], stored).Counts.Done));
        // One more than was finished: it is not clear who is new, so nobody is swallowed.
        var third = Staged("name:muster max", (TakeoverField.LastName, "Muster"), (TakeoverField.Email, "neu@example.org"));
        Assert.Equal(3, TakeoverImport.Plan([father, son, third], stored).Counts.New);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("1950-01-01", null)]
    [InlineData(null, "1980-01-01")]
    [InlineData("1950-01-01", "1980-01-01")]
    public void A_picture_only_adds_rows_and_never_takes_an_equal_name_for_the_same_person(string? fatherBorn, string? sonBorn)
    {
        var source = Guid.NewGuid();
        static StagedRow Max(string city, string? born) => Staged("name:muster max",
            [(TakeoverField.FirstName, "Max"), (TakeoverField.LastName, "Muster"), (TakeoverField.City, city), .. born is null ? Array.Empty<(TakeoverField, string)>() : [(TakeoverField.BirthDate, born)]]);
        var (father, son) = (Max("Graz", fatherBorn), Max("Villach", sonBorn));
        var other = Staged("name:probe anna", (TakeoverField.FirstName, "Anna"), (TakeoverField.LastName, "Probe"));
        var stored = new List<TakeoverRow> { Stored(source, father), Stored(source, other) };
        var plan = TakeoverImport.PlanAdditions([son], stored);
        Assert.Null(Assert.Single(plan.Pairs).Known);
        Assert.Equal(new ImportCounts(1, 1, 0, 0, 0, 0), plan.Counts);
        // Exactly the same content is the same row.
        plan = TakeoverImport.PlanAdditions([Max("Graz", fatherBorn), son], stored);
        Assert.Same(stored[0], plan.Pairs[0].Known);
        Assert.Equal(new ImportCounts(2, 1, 0, 1, 0, 0), plan.Counts);
        // Nothing is left of a finished person to compare with, so the son is not swallowed.
        (stored[0].Data, stored[0].ContentHash) = ("{}", "");
        Assert.Equal(1, TakeoverImport.PlanAdditions([son], stored).Counts.New);
    }

    [Fact]
    public void Another_birth_date_and_nothing_else_in_common_is_another_person()
    {
        var source = Guid.NewGuid();
        var father = Staged("name:muster max", (TakeoverField.LastName, "Muster"), (TakeoverField.BirthDate, "1950-01-01"), (TakeoverField.Email, "alt@example.org"));
        var son = Staged("name:muster max", (TakeoverField.LastName, "Muster"), (TakeoverField.BirthDate, "1980-01-01"), (TakeoverField.Email, "jung@example.org"));
        var plan = TakeoverImport.Plan([son], [Stored(source, father)]);
        Assert.Equal((1, 0, 1), (plan.Counts.New, plan.Counts.Updated, plan.Counts.Missing));
        // A corrected birth date with the same address stays the same person, and so does a row with a key of its own.
        var corrected = Staged("name:muster max", (TakeoverField.LastName, "Muster"), (TakeoverField.BirthDate, "1950-01-02"), (TakeoverField.Email, "alt@example.org"));
        Assert.Equal(1, TakeoverImport.Plan([corrected], [Stored(source, father)]).Counts.Updated);
        Assert.Equal(1, TakeoverImport.Plan([son with { Key = "key:7" }], [Stored(source, father with { Key = "key:7" })]).Counts.Updated);
    }
}
