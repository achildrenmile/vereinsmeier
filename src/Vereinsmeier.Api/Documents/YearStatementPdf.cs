using Vereinsmeier.Api.Platform;
using MigraDoc.DocumentObjectModel;
using Vereinsmeier.Api.Cash;
using static Vereinsmeier.Api.Documents.ReportLayout;

namespace Vereinsmeier.Api.Documents;

/// <summary>Einnahmen-Ausgaben-Rechnung of a year as PDF: categories, accounts with opening/closing balances, balance check.</summary>
public static class YearStatementPdf
{
    public static byte[] Render(ClubOptions club, YearStatement s, IReadOnlyList<BalanceCheckLine> checks, DateTimeOffset createdAt) =>
        ReportLayout.Render(Build(club, s, checks, createdAt));

    public static string PlainText(ClubOptions club, YearStatement s, IReadOnlyList<BalanceCheckLine> checks, DateTimeOffset createdAt) =>
        ReportLayout.PlainText(Build(club, s, checks, createdAt));

    private static Document Build(ClubOptions club, YearStatement s, IReadOnlyList<BalanceCheckLine> checks, DateTimeOffset createdAt)
    {
        var state = s.Closed ? "abgeschlossen" : "vorläufig, Jahr nicht abgeschlossen";
        var (doc, section) = Create($"Einnahmen-Ausgaben-Rechnung {s.Year}", club,
            $"Zeitraum 01.01.{s.Year} – 31.12.{s.Year} · {state} · erstellt am {createdAt.ToString("dd.MM.yyyy HH:mm", De)}");

        Heading(section, "Einnahmen und Ausgaben nach Kategorie");
        var cat = Table(section, ("Kategorie", 7.8, false), ("Einnahmen", 3, true), ("Ausgaben", 3, true), ("Saldo", 3, true));
        foreach (var c in s.Categories)
            Row(cat, false, c.Category, Eur(c.Income), Eur(c.Expense), Eur(c.Net));
        Row(cat, true, "Summe", Eur(s.Income), Eur(s.Expense), Eur(s.Result));
        Text(section, s.Result >= 0 ? $"Überschuss {s.Year}: {Eur(s.Result)}" : $"Fehlbetrag {s.Year}: {Eur(-s.Result)}", true)
            .Format.SpaceBefore = Unit.FromPoint(6);

        Heading(section, "Konten: Anfangs- und Endbestand");
        var acc = Table(section, ("Konto", 4.3, false), ("Anfang 01.01.", 2.6, true), ("Einnahmen", 2.4, true), ("Ausgaben", 2.4, true),
            ("Umbuchungen", 2.4, true), ("Ende 31.12.", 2.7, true));
        foreach (var a in s.Accounts)
            Row(acc, false, $"{a.Name} ({(a.Kind == AccountKind.Bank ? "Bank" : "Kassa")})", Eur(a.Opening), Eur(a.Income), Eur(a.Expense), Eur(a.Transfers), Eur(a.Closing));
        Row(acc, true, "Gesamt", Eur(s.Opening), Eur(s.Income), Eur(s.Expense), Eur(s.Accounts.Sum(a => a.Transfers)), Eur(s.Closing));

        foreach (var a in s.Accounts.Where(a => a.Categories.Count > 0))
        {
            Heading(section, $"Kategorien je Konto: {a.Name}");
            var t = Table(section, ("Kategorie", 7.8, false), ("Einnahmen", 3, true), ("Ausgaben", 3, true), ("Saldo", 3, true));
            foreach (var c in a.Categories) Row(t, false, c.Category, Eur(c.Income), Eur(c.Expense), Eur(c.Net));
        }

        Heading(section, "Abgleich mit Kontoauszug zum Jahresende");
        var chk = Table(section, ("Konto", 4.3, false), ("Buchstand", 2.8, true), ("Laut Auszug", 2.8, true), ("Differenz", 2.6, true), ("Status", 4.3, false));
        foreach (var l in checks)
        {
            var status = l.StatementBalance is null ? "nicht erfasst"
                : l.Difference == 0 ? $"stimmt überein ({l.StatementDate:dd.MM.yyyy}{(l.Source == BalanceSource.Camt053 ? ", camt.053" : "")})"
                : l.Acknowledged ? $"Differenz bestätigt von {l.AcknowledgedBy}: {l.AcknowledgedNote}"
                : "Differenz offen";
            Row(chk, false, l.Name, Eur(l.BookBalance), l.StatementBalance is { } sb ? Eur(sb) : "–", l.Difference is { } d ? Eur(d) : "–", status);
        }

        if (s.Drafts > 0)
            Text(section, $"Hinweis: {s.Drafts} Buchung(en) im Entwurf warten auf Freigabe und sind nicht enthalten.")
                .Format.SpaceBefore = Unit.FromPoint(8);
        return doc;
    }
}
