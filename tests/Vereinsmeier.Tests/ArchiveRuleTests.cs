using Vereinsmeier.Api.Archive;

namespace Vereinsmeier.Tests;

/// <summary>The classification rules of the paper archive (UC-T-06) on invented texts. No database, no files.</summary>
public class ArchiveRuleTests
{
    private static readonly DateOnly Today = new(2026, 12, 12);
    private static readonly ArchiveOptions Options = new();

    private static Classification Classify(params string[] pages) =>
        ArchiveRules.Classify(pages.Select((t, i) => new PageText(i + 1, t)), Today, Options);

    [Fact]
    public void A_resolution_is_recognised_with_its_original_date_and_a_title()
    {
        var c = Classify("Beschlussprotokoll des Präsidiums\nDatum: 14.03.2019\nDas Präsidium beschließt einstimmig die Anschaffung eines Zeltes.\nAbstimmung: 4 Ja");
        Assert.Equal(ArchiveType.Resolution, c.Type);
        Assert.Equal(new DateOnly(2019, 3, 14), c.Date);
        Assert.Null(c.Unclear);
        Assert.Equal("Beschlussprotokoll des Präsidiums", c.Title);
        Assert.Contains("Beschlussprotokoll", c.Reasons);
    }

    [Theory]
    [InlineData("Protokoll der Generalversammlung\nTagesordnung\nAnwesend: 23 Mitglieder\nam 02.05.2018", ArchiveType.Minutes, 2018, 5, 2)]
    [InlineData("Rechnung Nr. 4711\nBaumarkt Muster GmbH\nRechnungsdatum 03.12.2026\nSumme EUR 12,90\nMwSt 20%", ArchiveType.Receipt, 2026, 12, 3)]
    [InlineData("Aufnahmeantrag\nHiermit beantrage ich die Aufnahme als Mitglied.\nGeburtsdatum: 01.02.1990", ArchiveType.Application, 0, 0, 0)]
    [InlineData("Mietvertrag\nVertragspartner: Vermieter und Verein\nLaufzeit: 5 Jahre\nKündigungsfrist 3 Monate\nvom 1. Juli 2020", ArchiveType.Contract, 2020, 7, 1)]
    [InlineData("Betreff: Förderansuchen\nSehr geehrte Damen und Herren,\nanbei unser Ansuchen.\nMit freundlichen Grüßen\nDatum: 2021-06-15", ArchiveType.Letter, 2021, 6, 15)]
    public void Every_type_has_rules_that_explain_the_choice(string text, ArchiveType type, int year, int month, int day)
    {
        var c = Classify(text);
        Assert.Equal(type, c.Type);
        Assert.Null(c.Unclear);
        Assert.NotEmpty(c.Reasons);
        Assert.Equal(year == 0 ? null : new DateOnly(year, month, day), c.Date);
    }

    [Fact]
    public void Letter_title_is_the_subject_line()
    {
        var c = Classify("Verein Muster\nBetreff: Förderansuchen Zelt\nSehr geehrte Damen und Herren,\nMit freundlichen Grüßen\nam 15.06.2021");
        Assert.Equal("Förderansuchen Zelt", c.Title);
    }

    [Theory]
    [InlineData("Eine Seite ohne jeden Hinweis auf eine Art von Unterlage, nur etwas Text am 01.02.2020", Unclear.FewHints)]
    [InlineData("Protokoll\nTagesordnung\nAnwesend: alle\nBeschlussprotokoll\nBeschluss Nr. 4\nam 01.02.2020", Unclear.Contradiction)]
    [InlineData("Beschlussprotokoll des Präsidiums\nDas Präsidium beschließt einstimmig die Anschaffung.", Unclear.NoDate)]
    [InlineData("Beschlussprotokoll des Präsidiums\n01.02.2020 und 03.04.2021\nDas Präsidium beschließt einstimmig die Anschaffung.", Unclear.ManyDates)]
    [InlineData("~~ ## 12", Unclear.NoText)]
    [InlineData("", Unclear.NoText)]
    public void Below_the_threshold_or_with_a_contradiction_the_document_is_unclear(string text, string reason)
    {
        var c = Classify(text);
        Assert.Equal(reason, c.Unclear);
    }

    [Fact]
    public void A_marked_date_beats_other_dates_and_the_future_is_ignored()
    {
        var c = Classify("Beschlussprotokoll\nSitzung am 14.03.2019, Entwurf vom 01.01.2019\nDas Präsidium beschließt einstimmig.\nNächste Sitzung 01.01.2030");
        Assert.Equal(new DateOnly(2019, 3, 14), c.Date);
        Assert.Null(c.Unclear);
        Assert.Null(Classify("Beschlussprotokoll\nDas Präsidium beschließt einstimmig.\nAm 01.01.2030").Date);
    }

    [Theory]
    [InlineData("Datum: 1.3.99", 1999, 3, 1)]
    [InlineData("Datum: 5. März 2018", 2018, 3, 5)]
    [InlineData("Datum: 5. Maerz 2018", 2018, 3, 5)]
    [InlineData("Datum: 05.03.18", 2018, 3, 5)]
    public void Date_formats(string line, int y, int m, int d)
    {
        var (date, many) = ArchiveRules.FindDate(ArchiveRules.Fold(line), Today);
        Assert.Equal(new DateOnly(y, m, d), date);
        Assert.False(many);
    }

    [Theory]
    [InlineData("Datum: 31.02.2020")]
    [InlineData("Datum: 12.13.2020")]
    [InlineData("Datum: 01.01.1850")]
    public void Impossible_dates_are_no_dates(string line) => Assert.Null(ArchiveRules.FindDate(ArchiveRules.Fold(line), Today).Date);

    [Fact]
    public void Fold_writes_umlauts_out_and_ignores_case()
    {
        Assert.Equal("kuendigungsfrist beschliesst grueezi", ArchiveRules.Fold("KÜNDIGUNGSFRIST Beschließt Grüezi"));
        // Decomposed letters (a base letter and a combining mark) give the same result as the ready-made ones.
        Assert.Equal("maerz", ArchiveRules.Fold("März"));
    }

    [Fact]
    public void Persons_are_found_by_full_name_in_either_order_and_only_then()
    {
        var anna = Guid.NewGuid();
        var bert = Guid.NewGuid();
        var carl = Guid.NewGuid();
        var found = ArchiveRules.FindPersons("Antrag von Musterfrau, Anna und Bert Beispiel. Carlo Test",
            [(anna, "Anna", "Musterfrau"), (bert, "Bert", "Beispiel"), (carl, "Carl", "Test")]);
        Assert.Equal([anna, bert], found);
        Assert.Empty(ArchiveRules.FindPersons("Anna", [(anna, "Anna", "Musterfrau")]));
    }

    [Fact]
    public void Pages_are_split_at_beginnings_and_blank_pages()
    {
        const string Filler = "Das ist eine Seite mit genug Text, damit sie nicht leer ist und weitergeht.";
        var pages = new[]
        {
            "Protokoll der Sitzung\n" + Filler, "Seite 2\n" + Filler, // minutes of two pages
            "Rechnung Nr. 1\n" + Filler,                            // starts without a blank page
            "", "Eine Seite ohne Anfang\n" + Filler,                 // after a blank page
            "Sehr geehrte Damen und Herren\n" + Filler, "- 2 -\n" + Filler,
        }.Select((t, i) => new PageText(i + 1, t)).ToList();
        Assert.Equal([(1, 2), (3, 3), (5, 5), (6, 7)], ArchiveRules.Split(pages));
        Assert.Empty(ArchiveRules.Split([new(1, ""), new(2, "  ")]));
    }

    [Fact]
    public void Retention_counts_from_the_later_of_document_date_and_filing_day()
    {
        var o = new ArchiveOptions { ApplicationYears = 3, LetterYears = 0 };
        // An old document is kept for the years from the day it is filed, so that nothing is due at once.
        Assert.Equal(new DateOnly(2029, 12, 12), ArchiveRules.RetainUntil(ArchiveType.Application, new DateOnly(1999, 1, 1), Today, o));
        Assert.Equal(new DateOnly(2029, 12, 12), ArchiveRules.RetainUntil(ArchiveType.Application, null, Today, o));
        Assert.Null(ArchiveRules.RetainUntil(ArchiveType.Letter, Today, Today, o));
        Assert.Null(ArchiveRules.RetainUntil(ArchiveType.Resolution, Today, Today, o));
        Assert.Null(ArchiveRules.RetainUntil(ArchiveType.Minutes, Today, Today, o));
    }

    [Fact]
    public void Every_hard_limit_has_a_ceiling()
    {
        Assert.Equal(ArchiveOptions.HardMaxFileBytes, new ArchiveOptions { MaxFileBytes = long.MaxValue }.MaxFileBytes);
        Assert.Equal(1, new ArchiveOptions { MaxFileBytes = -5 }.MaxFileBytes);
    }

    [Fact]
    public void The_text_of_a_document_is_not_part_of_the_result()
    {
        const string secret = "Geheimer Beschlusstext";
        var c = Classify($"Beschlussprotokoll\nDatum: 14.03.2019\nDas Präsidium beschließt einstimmig.\n{secret}");
        Assert.DoesNotContain(secret, string.Join('|', c.Reasons) + c.Title);
    }
}
