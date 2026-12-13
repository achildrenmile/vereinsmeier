namespace Vereinsmeier.Api.Privacy;

public sealed record ProcessingTemplate(string Key, string Title, string Purpose, string LegalBasis, string PersonCategories, string DataCategories, string Recipients);

/// <summary>
/// Generic entries for what this app processes, derived from its entities, mails and jobs. Whoever adds processing of
/// personal data to the app extends them. What only the club can know is marked with <see cref="Todo"/> and blocks the approval.
/// To add one: an entry in <see cref="All"/> and its periods in <see cref="RetentionPeriods.For"/>.
/// </summary>
public static class ProcessingTemplates
{
    public const string Applications = "applications";
    public const string Members = "members";
    public const string Takeover = "takeover";
    public const string Fees = "fees";
    public const string Cash = "cash";
    public const string Auditors = "auditors";
    public const string Offices = "offices";
    public const string Governance = "governance";
    public const string Inventory = "inventory";
    public const string Mail = "mail";
    public const string Login = "login";
    public const string Privacy = "privacy";
    public const string AiRecognition = "ai-recognition";

    public const string Todo = "[bitte ergänzen";

    public const string ThirdCountries = "[bitte ergänzen: keine Übermittlung in Drittländer, oder Land, Empfänger und Garantien]";

    public const string SecurityMeasures =
        "Zugriff nur mit persönlicher Anmeldung und nach Rollen; Mitglieder sehen nur ihre eigenen Daten.\n"
        + "Zweiter Faktor für Präsidium, Kassier und Rechnungsprüfung im Anmeldedienst.\n"
        + "Änderungsprotokoll mit Prüfsummenkette: wer hat wann was geändert.\n"
        + "Automatische Löschung und Anonymisierung nach den angeführten Fristen.\n"
        + "[bitte ergänzen: Verschlüsselung, Datensicherung, Updates und Zugang zum Server]";

    private const string Hosting = "Intern: Präsidium. Extern: [bitte ergänzen: Anbieter für Hosting und E-Mail]";

    public static readonly IReadOnlyList<ProcessingTemplate> All =
    [
        new(Applications, "Mitgliedsanträge und Aufnahme",
            "Annahme, Prüfung und Entscheidung von Mitgliedsanträgen, Bestätigung der E-Mail-Adresse, Zustimmung der erziehungsberechtigten Person bei Minderjährigen, erste Zahlung, Kursanmeldung und Onboarding",
            "Art. 6 Abs. 1 lit. b DSGVO (vorvertragliche Maßnahmen und Mitgliedschaft); Art. 6 Abs. 1 lit. a DSGVO für die freiwillige Foto-Einwilligung",
            "Antragstellende, weitere Personen im Haushalt, erziehungsberechtigte Personen",
            "Name, Adresse, E-Mail, Telefon, Geburtsdatum, Rufzeichen, Beitragskategorie, Nachweis für eine Ermäßigung, Erklärungen mit Textversion und Zeitpunkt, Kurs und Kursgebühr, Entscheidung, interne Notiz, Zahlungsstatus",
            Hosting),
        new(Members, "Mitgliederverwaltung",
            "Führung der Mitgliederliste, Mitgliedsart und Status, Kontakt, Familienmitgliedschaft, Austritt und Beendigung, Selbstauskunft im Mitgliederbereich, Nachweis der Foto-Einwilligung",
            "Art. 6 Abs. 1 lit. b DSGVO (Mitgliedschaft); Art. 6 Abs. 1 lit. a DSGVO für die freiwillige Foto-Einwilligung",
            "Aktive und ehemalige Mitglieder",
            "Mitgliedsnummer, Name, Adresse, E-Mail, Telefon, Geburtsdatum, Rufzeichen, Mitgliedsart und deren Änderungen, Funktion im Präsidium, Haushalt, Eintritt und Austritt mit Grund, Beitragskategorie und Gültigkeit des Nachweises, Erklärungen und Einwilligungen, Onboarding-Punkte",
            Hosting),
        new(Takeover, "Übernahme bestehender Mitgliederdaten",
            "Einmalige Zusammenführung der bisherigen Listen, Klärung von Dubletten und Widersprüchen, Feststellung der Mitglieder, Ergänzung der eigenen Daten über einen persönlichen Link, Anlage der Mitglieder in der App",
            "Art. 6 Abs. 1 lit. b DSGVO (Mitgliedschaft); Art. 6 Abs. 1 lit. f DSGVO (richtige und vollständige Mitgliederliste); Art. 6 Abs. 1 lit. a DSGVO für die freiwillige Foto-Einwilligung",
            "Mitglieder und mögliche Mitglieder aus den bisherigen Listen, erziehungsberechtigte Personen",
            "Aus Mitgliederliste, Website-Konten, E-Mail-Kontakten, Chatgruppe, Kontoauszügen und Antragsformularen: Name, E-Mail, Telefon, Rufzeichen, Geburtsdatum, Adresse, Eintritt, Beitragskategorie, Benutzername, Rolle und Tag der Registrierung, letzte Zahlung mit Betrag; Haushalt, interne Notiz, Entscheidung; Angaben und Erklärungen über den persönlichen Link",
            Hosting),
        new(Fees, "Mitgliedsbeiträge, Zahlungen und Mahnungen",
            "Vorschreibung der Beiträge mit Zahlungscode, Einlesen von Kontoauszügen, Zuordnung von Zahlungen, Erinnerungen und Mahnungen",
            "Art. 6 Abs. 1 lit. b DSGVO (Mitgliedschaft); Art. 6 Abs. 1 lit. c DSGVO (Aufbewahrung nach § 132 BAO)",
            "Mitglieder, Antragstellende, weitere Personen mit Zahlungen auf das Vereinskonto",
            "Beitragsjahr, Kategorie, Betrag, Fälligkeit, Verwendungszweck, Mahnstufe, Zahlername, IBAN, Buchungstag und Buchungstext",
            "Intern: Präsidium, Kassier. Extern: kontoführende Bank; [bitte ergänzen: Anbieter für Hosting und E-Mail]"),
        new(Cash, "Kassabuch, Belege und Rechnungsprüfung",
            "Aufzeichnung der Einnahmen und Ausgaben, Ablage und Texterkennung von Belegen auf dem eigenen Server, Freigabe von Ausgaben, Jahresabschluss, Rechnungsprüfung",
            "Art. 6 Abs. 1 lit. c DSGVO (§ 21 VerG, § 132 BAO)",
            "Mitglieder, Lieferanten, Einreichende von Belegen, Kassier, Präsidium, Rechnungsprüfer",
            "Datum, Betrag, Kategorie, Gegenpartei, Buchungstext, Belegbild samt Inhalt, Absenderadresse des Belegs, Namen der freigebenden und prüfenden Personen, Prüfbefunde und Prüfbericht",
            "Intern: Präsidium, Kassier, Rechnungsprüfer. Extern: auf Verlangen die Abgabenbehörde; [bitte ergänzen: Anbieter für Hosting und E-Mail]"),
        new(Auditors, "Funktionsperioden der Rechnungsprüfung",
            "Nachweis von Wahl oder Auswahl der Rechnungsprüfer, Prüfung der Unabhängigkeit, Zugang zu den Finanzdaten der zu prüfenden Jahre, Erinnerung vor dem Ende der Funktionsperiode",
            "Art. 6 Abs. 1 lit. c DSGVO (§ 5 Abs. 5 und § 21 VerG); Art. 6 Abs. 1 lit. f DSGVO (Verwaltung des Zugangs)",
            "Rechnungsprüfer, die Mitglied sind oder von außen kommen",
            "Name und E-Mail externer Personen oder Bezug zum Mitglied, Tag der Wahl oder Auswahl, Beschluss, Beginn und Ende, Rechnungsjahre, Notiz zum vorzeitigen Ende, Vermerke zur Rolle im Anmeldedienst",
            Hosting),
        new(Offices, "Funktionen im Präsidium und Meldungen an die Vereinsbehörde",
            "Nachweis von Wahl, Kooptierung und Ende der Funktionen im Präsidium, Erinnerung vor dem Ende der Funktionsperiode, Vorbereitung und Nachweis der Meldungen an die Vereinsbehörde",
            "Art. 6 Abs. 1 lit. c DSGVO (§ 5 und § 14 VerG); Art. 6 Abs. 1 lit. f DSGVO (Vereinsgeschichte und Verwaltung des Zugangs)",
            "Aktive und ehemalige Mitglieder des Präsidiums",
            "Bezug zum Mitglied, Funktion, Tag der Wahl oder Kooptierung, Beschluss, Beginn und Ende mit Grund, Notiz, Vermerke zur Rolle im Anmeldedienst; für eine offene Meldung zusätzlich Geburtsdatum, Geburtsort und Zustellanschrift; Datum, Weg und Bestätigung der Meldung; Zustellanschrift des Vereins",
            "Intern: Präsidium; aktuelle Funktionen mit Namen auch alle Mitglieder. Extern: Vereinsbehörde; [bitte ergänzen: Anbieter für Hosting und E-Mail]"),
        new(Governance, "Beschlüsse, Sitzungen und Generalversammlung",
            "Einladung, Anwesenheit, Anträge, Abstimmungen, Umlaufbeschlüsse, Protokolle und Beschlussregister",
            "Art. 6 Abs. 1 lit. b DSGVO (Mitgliedschaft und Statuten); Art. 6 Abs. 1 lit. c DSGVO (VerG)",
            "Mitglieder, Präsidium, von Beschlüssen betroffene Personen",
            "Name, Anwesenheit, Name und Funktion zum Zeitpunkt des Abschlusses im Protokoll, Anträge, Stimmabgabe bei Umlaufbeschlüssen, Befangenheit, Beschluss- und Protokolltext",
            Hosting),
        new(Inventory, "Inventar und Ausleihe",
            "Verwaltung der Gegenstände des Vereins, Ausleihe mit Rückgabedatum, Erinnerung, Wartung",
            "Art. 6 Abs. 1 lit. b DSGVO (Leihe im Rahmen der Mitgliedschaft); Art. 6 Abs. 1 lit. f DSGVO (Schutz des Vereinsvermögens)",
            "Ausleihende Mitglieder, verantwortliche Personen",
            "Gegenstand, Ausleihdatum, Rückgabedatum, Zustand, Erinnerungen, verantwortliche Person, Fotos der Gegenstände",
            Hosting),
        new(Mail, "E-Mail-Versand",
            "Versand von Bestätigungen, Vorschreibungen, Mahnungen, Einladungen und Erinnerungen; Nachweis des Versands; Empfang von Belegen per E-Mail",
            "Art. 6 Abs. 1 lit. b DSGVO (Mitgliedschaft); Art. 6 Abs. 1 lit. f DSGVO (Nachweis des Versands)",
            "Mitglieder, Antragstellende, erziehungsberechtigte Personen, Präsidium, Einsendende von Belegen",
            "E-Mail-Adresse, Betreff, Text, Anhänge, Zeitpunkt und Ergebnis des Versands",
            "Intern: Präsidium. Extern: [bitte ergänzen: Anbieter für E-Mail]"),
        new(Login, "Anmeldung und Änderungsprotokoll",
            "Anmeldung mit persönlichem Konto, Rollen und zweitem Faktor, Einladung neuer Mitglieder, Schutz vor Missbrauch, Nachvollziehbarkeit von Änderungen",
            "Art. 6 Abs. 1 lit. f DSGVO (sicherer Betrieb); Art. 6 Abs. 1 lit. c DSGVO (Sicherheit und Nachweis nach Art. 5 Abs. 2 und Art. 32 DSGVO)",
            "Alle Personen mit Zugang, Besucher des Antragsformulars",
            "Kontokennung, Benutzername, Name, E-Mail, Rollen und Anmeldedaten im Anmeldedienst; Änderungen mit Person, Zeitpunkt, altem und neuem Wert; IP-Adresse nur kurz im Arbeitsspeicher zur Begrenzung der Anfragen",
            "Intern: Präsidium, technische Administration. Extern: [bitte ergänzen: Anbieter für Hosting]"),
        new(Privacy, "Datenschutz: Anfragen, Einwilligungen und Datenpannen",
            "Beantwortung von Betroffenenanfragen, Nachweis von Einwilligungen und Widerrufen, Dokumentation von Datenpannen",
            "Art. 6 Abs. 1 lit. c DSGVO (Art. 7, 12 bis 22, 30, 33 und 34 DSGVO)",
            "Anfragende Personen, Mitglieder, Kontaktperson für Datenschutz",
            "Name, E-Mail, Art und Inhalt der Anfrage, Art der Identitätsprüfung, Antwort, Fristen; Erklärungen mit Textversion, Zeitpunkt und Widerruf",
            "Intern: Präsidium, Kontaktperson für Datenschutz. Extern: im Anlassfall die Datenschutzbehörde; [bitte ergänzen: Anbieter für Hosting und E-Mail]"),
        new(AiRecognition, "Optionale KI-Erkennung von Bildern und Scans (nur wenn der Verein sie einschaltet)",
            "Vorschlag der Daten aus fotografierten Listen und Formularen der Mitgliederübernahme, damit sie nicht von Hand abgetippt werden müssen. Nur einzeln oder als markierter Stapel freigegebene Bilder werden an den Dienst gesendet; Listen und Tabellen werden in der App gelesen und nie gesendet. Eine Person prüft jeden Vorschlag und bestätigt ihn. [bitte prüfen: Der Verein entscheidet, ob er die Funktion überhaupt einsetzt.]",
            "Art. 6 Abs. 1 lit. f DSGVO (richtige und vollständige Mitgliederliste mit vertretbarem Aufwand); [bitte prüfen: Interessenabwägung, Notwendigkeit gegenüber dem Abtippen von Hand, und ob die Information der betroffenen Personen reicht]",
            "Personen auf den Listen und Formularen, die der Verein übernimmt, auch Personen, die kein Mitglied werden",
            "Das freigegebene Bild (verkleinert, ohne Metadaten wie Aufnahmeort oder Kamera) mit allem, was darauf steht, meist Name, Adresse, E-Mail, Telefon, Geburtsdatum und Rufzeichen; zurück kommt der gelesene Text als Vorschlag. Die App sendet keine Namen, Dateinamen oder Kennungen dazu. Sie protokolliert, welches Bild (Prüfwert), wer, wann und mit welchem Modell freigegeben hat, nicht den Inhalt.",
            "Intern: Präsidium. Extern: Auftragsverarbeiter nach Eintrag unter „Dienstleister“ (Anthropic, USA, Drittland); [bitte ergänzen: Anbieter für Hosting]"),
    ];
}
