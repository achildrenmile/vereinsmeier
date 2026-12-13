using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Privacy;

/// <summary>
/// The erasure periods of the app's own processing as text, always from the current settings and rules, so nobody
/// types them a second time. The texts also say what the app does not delete on its own.
/// </summary>
public static class RetentionPeriods
{
    public static string For(string? templateKey, ClubOptions club, PrivacySettings privacy)
    {
        var a = club.Application;
        var financial = Math.Max(RetentionRules.MinFinancialYears, club.FinancialRetentionYears);
        string[] lines = templateKey switch
        {
            ProcessingTemplates.Applications =>
            [
                $"Unbestätigte Anträge: Löschung {Days(Math.Max(1, a.ConfirmationDays))} nach dem Absenden; "
                    + $"bei Minderjährigen frühestens {Days(ApplicationIntake.GuardianDays)} nach der Anfrage an die erziehungsberechtigte Person.",
                $"Abgelehnte, verfallene und geschlossene Anträge: Löschung {Months(a.ClosedRetentionMonths)} nach dem Abschluss, samt Nachweis und zugehörigen E-Mails.",
                "Angenommene Anträge: Löschung gemeinsam mit den Personendaten des Mitglieds.",
            ],
            ProcessingTemplates.Members =>
            [
                $"Personendaten: Anonymisierung {Months(club.PersonalDataRetentionMonths)} nach dem Austritt, sofern kein Beitrag, keine Ausleihe und keine Betroffenenanfrage offen ist und keine Funktionsperiode im Präsidium oder als Rechnungsprüfer läuft.",
                "Die Begründung einer Beendigung wegen Beitragsrückstand oder eines Ausschlusses wird mit allen Fassungen zum selben Zeitpunkt gelöscht.",
                "Danach bleiben nur Mitgliedsnummer, Daten der Mitgliedschaft, Art und Tag einer Beendigung und Beträge ohne Namen.",
            ],
            ProcessingTemplates.Takeover =>
            [
                "Übernommene Personen und Personen, die kein Mitglied sind: Löschung der Angaben mit der Übernahme. Bis zum Ende der Frist bleiben nur Prüfwerte (Hash), damit ein erneuter Import die Person nicht wieder anlegt.",
                $"Alles Übrige samt E-Mails zum persönlichen Link: Löschung {Days(Math.Max(1, club.Takeover.RetentionDays))} nach dem letzten Import oder sobald niemand mehr offen ist.",
                "Hochgeladene Dateien speichert die App nicht. Die Listen außerhalb der App löscht der Verein von Hand.",
            ],
            ProcessingTemplates.Fees =>
            [
                $"Zahlername, IBAN und Verwendungszweck zugeordneter Zahlungen: Entfernung nach {Years(financial)} ab Ende des Kalenderjahres (§ 132 BAO), sofern das Mitglied anonymisiert ist.",
                "Beitragsvorschreibungen bleiben ohne Namen erhalten. Mahnpausen und die Begründung einer Abschreibung: Löschung mit der Anonymisierung des Mitglieds.",
                "Bankzeilen ohne Zuordnung zu einem Mitglied löscht die App nicht automatisch.",
            ],
            ProcessingTemplates.Cash =>
            [
                $"Buchungen und Belege: Aufbewahrung mindestens {financial} Jahre ab Ende des Kalenderjahres (§ 132 BAO).",
                "Wer eine Buchung erfasst oder freigegeben hat (Name, Benutzerkonto, Funktion, Zeitpunkt), bleibt als Teil der Buchung erhalten.",
                "Belege und Buchungen ohne Bezug zu einem Mitglied löscht die App danach nicht automatisch; die Löschung erfolgt von Hand.",
            ],
            ProcessingTemplates.Auditors =>
            [
                $"Externe Personen: Entfernung von Name, E-Mail und Notiz {Months(Math.Max(0, club.PersonalDataRetentionMonths))} nach dem letzten Tag der letzten Funktionsperiode.",
                "Mitglieder: gemeinsam mit den Personendaten des Mitglieds, frühestens nach dem Ende der Funktionsperiode.",
                "Zeitraum, Rechnungsjahre und Beschluss bleiben ohne Namen. In gespeicherten Prüfberichten bleiben die Namen als Teil des Berichts.",
            ],
            ProcessingTemplates.Offices =>
            [
                "Geburtsort sowie abweichendes Geburtsdatum und abweichende Anschrift für eine Meldung: Löschung, sobald die Meldung als erledigt oder nicht nötig eingetragen ist, "
                    + $"spätestens {Months(club.Offices.ReportDetailMonths)} nach der Eingabe, auch wenn sie noch offen ist.",
                "Name, Notizen und Bestätigung der Meldung: gemeinsam mit den Personendaten des Mitglieds, frühestens nach dem Ende der Funktion und der offenen Meldungen.",
                "Funktion, Zeitraum und Beschluss bleiben ohne Namen als Vereinsgeschichte. In Protokollen und Beschlüssen bleiben die Namen.",
                "Zustellanschrift des Vereins: bis zur nächsten Änderung.",
            ],
            ProcessingTemplates.Handover =>
            [
                $"Abgeschlossene Übergaben samt Protokoll: Löschung {Months(club.Handover.RetentionMonths)} nach dem Abschluss.",
                "Vermerke zu Punkten und der Bezug zum Mitglied: Entfernung mit der Anonymisierung des Mitglieds; eine offene Übergabe verhindert sie.",
                "Liste der anvertrauten Zugänge: bis zur Änderung durch das Präsidium; Halter und Vertretung werden mit der Anonymisierung des Mitglieds entfernt.",
            ],
            ProcessingTemplates.Governance =>
            [
                "Beschlüsse und Protokolle: dauerhafte Aufbewahrung als Nachweis der Vereinsgebarung; keine automatische Löschung.",
                "Name und Funktion in Anwesenheitsliste und Befangenheit: Entfernung mit der Anonymisierung des Mitglieds. Namen, die im Text von Beschlüssen und Protokollen stehen, bleiben.",
            ],
            ProcessingTemplates.Tasks =>
            [
                $"Erledigte und entfallene Aufgaben ohne Beschluss: Löschung {Months(Vereinsmeier.Api.Tasks.TaskRules.RetentionMonths(club))} nach dem Abschluss, samt E-Mails dazu.",
                "Aufgaben zu einem Beschluss: dauerhafte Aufbewahrung gemeinsam mit dem Beschluss als Nachweis der Umsetzung.",
                "Bezug zur verantwortlichen und zur abschließenden Person: Entfernung mit der Anonymisierung des Mitglieds, auch der volle Name in den Texten.",
            ],
            ProcessingTemplates.Inventory =>
            [
                $"Ausleihen und Verantwortung für Gegenstände: Der Bezug zur Person entfällt mit der Anonymisierung des Mitglieds ({Months(club.PersonalDataRetentionMonths)} nach dem Austritt).",
            ],
            ProcessingTemplates.Mail =>
            [
                "E-Mails an Mitglieder und über Mitglieder: Löschung mit der Anonymisierung; im Versandprotokoll bleiben Zeitpunkt und Betreff ohne Adresse und Namen.",
                "E-Mails zu Anträgen: Löschung gemeinsam mit dem Antrag.",
                "Übrige E-Mails löscht die App nicht automatisch.",
            ],
            ProcessingTemplates.CircularMails =>
            [
                $"Empfängerliste, einzelne E-Mails und ihr Eintrag im Versandprotokoll: Löschung {Months(Math.Max(1, club.CircularMail.RecipientRetentionMonths))} nach dem Versand, Einträge zu einer Person früher mit deren Anonymisierung.",
                $"Entwürfe: Löschung {Months(Math.Max(1, club.CircularMail.RecipientRetentionMonths))} nach der letzten Änderung.",
                "Zähler der Test-E-Mails je Zugang: Löschung nach einem Tag.",
                "Text, Anhänge, Zeitpunkt, absendende Person und Anzahl der E-Mails: dauerhaft im Archiv, ohne Empfänger.",
            ],
            ProcessingTemplates.Login =>
            [
                "Verknüpfung zwischen Login und Mitglied: Löschung mit der Anonymisierung des Mitglieds. Das Konto im Anmeldedienst löscht die App nicht, das erfolgt von Hand.",
                "Offener Punkt „Login löschen“ mit Benutzername und Kontokennung: bis eine Person die Löschung des Kontos bestätigt, dann werden beide entfernt. "
                    + $"Der Vermerk, wer wann bestätigt hat: Löschung {Months(privacy.RequestRetentionMonths)} danach.",
                "Änderungsprotokoll: dauerhaft, damit es unverändert nachweisbar bleibt. Bei Anträgen und Betroffenenanfragen enthält es keine Personendaten, bei Mitgliedern auch frühere Werte.",
            ],
            ProcessingTemplates.Privacy =>
            [
                $"Betroffenenanfragen: Löschung {Months(privacy.RequestRetentionMonths)} nach der Beantwortung.",
                "Datenpannen-Register, Verarbeitungsverzeichnis, Datenschutzinformation, Jahresprüfungen und Vermerke über Sicherheitstests: dauerhaft als Nachweis (Art. 5 Abs. 2 DSGVO).",
                "Einwilligungen und Erklärungen: Löschung mit der Anonymisierung des Mitglieds.",
            ],
            ProcessingTemplates.Archive =>
            [
                "Erkannter Text der Seiten: Löschung, sobald jede Unterlage der Datei abgelegt oder verworfen ist.",
                $"Anträge, Schreiben und Sonstiges: {Kept(club.Archive.ApplicationYears)} bzw. {Kept(club.Archive.LetterYears)} bzw. {Kept(club.Archive.OtherYears)} ab dem späteren von Datum der Unterlage und Ablage; "
                    + "danach löscht die App sie, außer jemand, mit dem sie verknüpft sind, ist noch Mitglied oder Antragsteller. Bei der Anonymisierung eines Mitglieds gehen seine Anträge mit dem Scan.",
                $"Verträge: {Kept(club.Archive.ContractYears)} ab dem späteren von Datum der Unterlage und Ablage; danach nur der Hinweis \"fällig\", die Löschung erfolgt von Hand.",
                "Beschlüsse und Protokolle: dauerhaft. Belege: wie in der Kassaführung. Das Original der Datei bleibt, solange eine Unterlage daraus aufbewahrt wird.",
            ],
            ProcessingTemplates.AiRecognition =>
            [
                "Bilder und gelesene Vorschläge in der App: Löschung zusammen mit dem Arbeitsbereich der Übernahme, spätestens " + Days(Math.Max(1, club.Takeover.RetentionDays)) + " nach dem letzten Import.",
                "Beim Dienst: nach den Angaben des Anbieters werden Eingaben und Antworten im Normalfall innerhalb von 30 Tagen gelöscht (Quelle: https://privacy.claude.com/en/articles/7996866-how-long-do-you-store-my-organization-s-data). [bitte prüfen: Frist, Ausnahmen (etwa bei Verstößen gegen die Nutzungsbedingungen oder rechtlichen Pflichten) und ob eine Vereinbarung ohne Speicherung (Zero Data Retention) gewünscht ist]",
                "Das Protokoll der App enthält Prüfwert, Person, Zeitpunkt und Modell, keine Inhalte; es bleibt dauerhaft.",
            ],
            _ => [],
        };
        return string.Join("\n", lines);
    }

    private static string Days(int n) => n == 1 ? "1 Tag" : $"{n} Tage";
    private static string Months(int n) => n == 1 ? "1 Monat" : $"{n} Monate";
    private static string Kept(int n) => n == 0 ? "dauerhaft" : $"{n} {(n == 1 ? "Jahr" : "Jahre")}";
    private static string Years(int n) => $"{n} Jahren";
}
