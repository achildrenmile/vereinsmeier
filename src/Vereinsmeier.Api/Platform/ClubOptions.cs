using Vereinsmeier.Api.Governance;

namespace Vereinsmeier.Api.Platform;

/// <summary>Club-specific configuration (section "Club"). No club data is hard-coded.</summary>
public sealed class ClubOptions
{
    public string Name { get; set; } = "Musterverein";
    public string Iban { get; set; } = "";
    public string? Bic { get; set; }
    public string ReferencePrefix { get; set; } = "MV";
    /// <summary>
    /// Directory with the club's config.json (the one the web app serves) and its logo, favicon and fonts: the one source
    /// for the branding. <see cref="LogoPath"/> and <see cref="PrimaryColor"/> win where set. Empty: no branding directory.
    /// </summary>
    public string? BrandingPath { get; set; }
    /// <summary>Logo for PDF documents and mails: path to a mounted PNG or JPEG file (square, at least 1024 px). Empty: no logo.</summary>
    public string? LogoPath { get; set; }
    /// <summary>Emblem for PDF documents and mails, right of the club name: path to a mounted PNG or JPEG file (tall and narrow). Empty: none.</summary>
    public string? EmblemPath { get; set; }
    /// <summary>Primary colour for PDF documents and mails as hex, e.g. "#1d4ed8". Empty or invalid: neutral dark grey.</summary>
    public string? PrimaryColor { get; set; }
    /// <summary>Share of the Präsidium that has to be present (ADR 0006).</summary>
    public QuorumOptions Quorum { get; set; } = new();
    /// <summary>Fixed number from before <see cref="Quorum"/>. Not used any more, only shown and logged if it is still configured.</summary>
    public int? PraesidiumQuorum { get; set; }
    /// <summary>Präsidium function whose vote decides a tie (casting vote).</summary>
    public string ChairFunction { get; set; } = "Präsident";
    /// <summary>Rule for circular resolutions in writing (Umlaufbeschluss).</summary>
    public CircularResolutionOptions CircularResolution { get; set; } = new();
    /// <summary>Majorities for expulsion, changes of the statutes and dissolution.</summary>
    public MajorityOptions Majorities { get; set; } = new();
    public int GeneralAssemblyNoticeDays { get; set; } = 14;
    public int MotionDeadlineDays { get; set; } = 3;
    /// <summary>Expenses above this amount need approval by a second person (four-eyes principle).</summary>
    public decimal ApprovalThreshold { get; set; } = 100m;
    /// <summary>Whose approval such an expense needs.</summary>
    public Cash.ExpenseApprovalOptions ExpenseApproval { get; set; } = new();
    public List<FeeCategoryOption> FeeCategories { get; set; } =
    [
        new() { Key = "single", Label = "Einzel", Amount = 30m },
        new() { Key = "family", Label = "Familie", Amount = 40m },
        new() { Key = "youth", Label = "Unter 18", Amount = 0m, MaxAge = 17 },
        new() { Key = "student", Label = "Schüler/Studierende", Amount = 0m, RequiresProof = true },
    ];
    public List<DunningLevelOption> DunningLevels { get; set; } =
    [
        new() { Level = 1, MonthsAfterDue = 1, Label = "Zahlungserinnerung" },
        new() { Level = 2, MonthsAfterDue = 1, DaysAfterDue = 14, Label = "Mahnung" },
    ];
    /// <summary>Full months of arrears after which the statutes allow ending the membership; from then on it is suggested.</summary>
    public int TerminationSuggestionMonths { get; set; } = 2;
    /// <summary>Days after the last reminder after which the Präsidium is told about an open claim.</summary>
    public int ArrearsReportDays { get; set; } = 14;

    /// <summary>Recipients of new-application notices. Empty: Präsident and Vizepräsidenten.</summary>
    public List<string> ApplicationNotificationEmails { get; set; } = [];
    /// <summary>Recipients of expiring exemption proof warnings. Empty: active members whose Präsidium function is "Kassier".</summary>
    public List<string> KassierEmails { get; set; } = [];
    /// <summary>Days before an exemption proof expires that the Kassier is warned.</summary>
    public int ExemptionProofWarningDays { get; set; } = 30;
    /// <summary>The Präsidium has answered the hint about the suggested reminder periods; it is not shown again.</summary>
    public bool DunningHintDone { get; set; }
    /// <summary>Statutes clause for ending a membership because of arrears, quoted in the letter. Empty: "den Statuten".</summary>
    public string ArrearsTerminationClause { get; set; } = "§ 9.4";
    /// <summary>
    /// Statutes clause for the expulsion because of conduct, quoted in the letter. Empty by default: the letter then refers to
    /// the statutes without a number, because a wrong clause in an expulsion is worse than none.
    /// </summary>
    public string ExpulsionClause { get; set; } = "";
    /// <summary>When the statutes allow an expulsion; shown above the field for the reason.</summary>
    public string ExpulsionGround { get; set; } = "Ein Ausschluss ist nur möglich, wenn das Mitglied durch sein Verhalten das Ansehen oder die Interessen des Vereins geschädigt oder gefährdet hat.";
    /// <summary>Hint to the internal arbitration body in the letter about an expulsion. Empty: no hint.</summary>
    public string ArbitrationText { get; set; } = "Wenn du mit dem Beschluss nicht einverstanden bist, kannst du dich an die Schlichtungseinrichtung des Vereins wenden.";
    /// <summary>Column mappings for bank CSV exports; empty means the built-in defaults (BankCsvFormat.Defaults).</summary>
    public List<Fees.BankCsvFormat> BankCsvFormats { get; set; } = [];
    /// <summary>Months after exit (or rejection) after which personal data is anonymised (GDPR storage limitation).</summary>
    public int PersonalDataRetentionMonths { get; set; } = 12;
    /// <summary>Years financial records are kept unchanged after the end of their calendar year (BAO § 132: 7).</summary>
    public int FinancialRetentionYears { get; set; } = 7;
    /// <summary>Texts of the fee and reminder mails; see <see cref="MailTemplate"/> for the placeholders.</summary>
    public MailTemplateOptions MailTemplates { get; set; } = new();
    /// <summary>Per member type: deciding body, vote, fee (UC-M-11).</summary>
    public Members.MemberTypeOptions MemberTypes { get; set; } = new();
    /// <summary>Terms of the auditors (UC-K-05).</summary>
    public AuditorOptions Auditors { get; set; } = new();
    /// <summary>Functions and terms of the Präsidium, reports to the authority (UC-G-01, UC-G-02).</summary>
    public Offices.OfficeOptions Offices { get; set; } = new();
    /// <summary>Tasks from resolutions and meetings (UC-B-05).</summary>
    public Tasks.TaskOptions Tasks { get; set; } = new();
    /// <summary>What is entrusted to people and the handover when somebody leaves (UC-G-03).</summary>
    public Handover.HandoverOptions Handover { get; set; } = new();
    /// <summary>Online application: declarations and deadlines (UC-M-01, M-02).</summary>
    public ApplicationOptions Application { get; set; } = new();
    /// <summary>Course open for booking; null: no course open (UC-M-09).</summary>
    public CourseOptions? Course { get; set; }
    /// <summary>Taking over existing member data (UC-T-01 to UC-T-04).</summary>
    public Takeover.TakeoverOptions Takeover { get; set; } = new();
    /// <summary>Circular mails to members (UC-N-01).</summary>
    public CircularMails.CircularMailOptions CircularMail { get; set; } = new();
    public Archive.ArchiveOptions Archive { get; set; } = new();
}

public sealed class ApplicationOptions
{
    /// <summary>
    /// The public form is open. Closed by default: the club opens it at go-live, and reaches it from its own website only.
    /// Paper applications and everything about submitted applications work either way.
    /// </summary>
    public bool OnlineOpen { get; set; }
    /// <summary>Reference of the framework resolution that delegates the decision, e.g. "P-2026-001".</summary>
    public string? FrameworkResolution { get; set; }
    public string? StatutesUrl { get; set; }
    public string? PrivacyUrl { get; set; }
    /// <summary>Stored with every declaration; change it whenever a text changes.</summary>
    public string TextVersion { get; set; } = "1";
    public string StatutesText { get; set; } = "Ich beantrage die Mitgliedschaft und erkenne die Statuten des Vereins an.";
    public string PrivacyText { get; set; } = "Ich habe die Datenschutzinformation zur Mitgliederverwaltung gelesen.";
    public string PhotoText { get; set; } =
        "Ich bin einverstanden, dass Fotos von Vereinsveranstaltungen, auf denen ich zu sehen bin, vom Verein veröffentlicht werden. "
        + "Diese Einwilligung ist freiwillig und jederzeit widerrufbar.";
    public int ConfirmationDays { get; set; } = 7;
    public int PaymentReminderDays { get; set; } = 14;
    public int PaymentLapseDays { get; set; } = 30;
    /// <summary>Rejected and lapsed applications are deleted after this time.</summary>
    public int ClosedRetentionMonths { get; set; } = 6;
    public int OnboardingReminderDays { get; set; } = 3;
}

/// <summary>Auditor terms. The minimum of two auditors and the deadlines of § 21 VerG are law and not configurable.</summary>
public sealed class AuditorOptions
{
    /// <summary>Length of a term according to the statutes.</summary>
    public int TermYears { get; set; } = 5;
    /// <summary>The Präsidium is reminded this long before a term ends, in time for the agenda of the general assembly.</summary>
    public int ReminderDays { get; set; } = 120;
    /// <summary>After this many consecutive terms the app hints at a change; 0: no hint.</summary>
    public int ChangeHintAfterTerms { get; set; } = 2;
}

public sealed class CourseOptions
{
    public string Name { get; set; } = "";
    public decimal Fee { get; set; }
    public DateOnly? StartsOn { get; set; }
}

public sealed class FeeCategoryOption
{
    public string Key { get; set; } = "";
    public string Label { get; set; } = "";
    public decimal Amount { get; set; }
    /// <summary>Category applies only up to this age (inclusive) on the due date.</summary>
    public int? MaxAge { get; set; }
    /// <summary>Category needs a valid proof (ExemptionProofUntil) on the due date.</summary>
    public bool RequiresProof { get; set; }
    /// <summary>Category used when age or proof no longer qualify.</summary>
    public string FallbackKey { get; set; } = "single";
}

public sealed class DunningLevelOption
{
    public int Level { get; set; }
    /// <summary>Calendar months after the due date; the days are added to them. The end of a shorter month counts (31 January → 28 February).</summary>
    public int MonthsAfterDue { get; set; }
    public int DaysAfterDue { get; set; }
    public string Label { get; set; } = "";
    /// <summary>Own mail text for this level; empty: <see cref="MailTemplateOptions.DunningBody"/>.</summary>
    public string? Text { get; set; }
}

/// <summary>Mail texts with placeholders such as {vorname}; defaults are the standard texts.</summary>
public sealed class MailTemplateOptions
{
    public string FeeNoticeSubject { get; set; } = "Mitgliedsbeitrag {jahr} – {verein}";
    public string FeeNoticeBody { get; set; } =
        "Liebe/r {vorname},\n\nanbei die Vorschreibung für den Mitgliedsbeitrag {jahr}: {betrag} €, fällig bis {faellig}."
        + "\n\nIBAN: {iban}\nVerwendungszweck: {verwendungszweck}\n\n"
        + "Im PDF ist ein QR-Code, den du mit deiner Banking-App scannen kannst.\n"
        + "\nDanke!\nDas Präsidium von {verein}";
    public string DunningSubject { get; set; } = "{stufe}: Mitgliedsbeitrag {jahr} – {verein}";
    public string DunningBody { get; set; } =
        "Liebe/r {vorname},\n\nfür den Mitgliedsbeitrag {jahr} ({betrag} €, fällig am {faellig}) haben wir noch keinen Zahlungseingang gefunden."
        + "\n\nIBAN: {iban}\nVerwendungszweck: {verwendungszweck}\n\n"
        + "Im PDF ist ein QR-Code, den du mit deiner Banking-App scannen kannst.\n"
        + "Falls du schon bezahlt hast, ist diese Nachricht gegenstandslos.\n"
        + "\nDanke!\nDas Präsidium von {verein}";
    public string LoanReminderSubject { get; set; } = "Rückgabe: {gegenstand} ({inventarnummer})";
    public string LoanReminderBody { get; set; } =
        "Liebe/r {vorname},\n\ndu hast \"{gegenstand}\" ({inventarnummer}) am {ausgeliehen} ausgeliehen. "
        + "Vereinbart war die Rückgabe bis {rueckgabe}. Bitte bring den Gegenstand zurück oder melde dich, wenn du ihn länger brauchst.\n\n"
        + "Danke!\nDas Präsidium von {verein}";
    public string AcceptanceSubject { get; set; } = "Willkommen bei {verein} – dein Mitgliedsantrag";
    /// <summary>{positionen}: one line per fee (membership, course).</summary>
    public string AcceptanceBody { get; set; } =
        "Liebe/r {vorname},\n\ndanke für deinen Antrag! Wir freuen uns, dich bei {verein} aufzunehmen. "
        + "Deine Mitgliedschaft beginnt, sobald der erste Mitgliedsbeitrag bei uns eingegangen ist.\n\n"
        + "{positionen}\nGesamt: {betrag} €\n\nIBAN: {iban}\nVerwendungszweck: {verwendungszweck}\n\n"
        + "Bitte überweise den Betrag bis {faellig}. Den QR-Code im Anhang kannst du mit deiner Banking-App scannen.\n\nDanke!\nDas Präsidium von {verein}";
    public string RejectionSubject { get; set; } = "Dein Mitgliedsantrag bei {verein}";
    public string RejectionBody { get; set; } =
        "Liebe/r {vorname},\n\ndanke für dein Interesse an {verein}. "
        + "Wir können deinen Antrag auf Mitgliedschaft leider nicht annehmen.\n\n"
        + "Wir wünschen dir alles Gute!\nDas Präsidium von {verein}";
}

/// <summary>At least this share of the Präsidium has to be present: 2 of 3, rounded up.</summary>
public sealed class QuorumOptions
{
    public int Parts { get; set; } = 2;
    public int OfParts { get; set; } = 3;
}

public sealed class CircularResolutionOptions
{
    /// <summary>All Präsidium members without a conflict must take part (abstaining counts as taking part).
    /// If false, the Präsidium quorum applies to the number of members who voted.</summary>
    public bool RequireAllToTakePart { get; set; } = true;
    /// <summary>All votes cast must be yes. If false, a simple majority decides (tie: casting vote of the chair).</summary>
    public bool RequireUnanimity { get; set; }
    /// <summary>Default deadline proposed in the UI.</summary>
    public int DefaultDeadlineDays { get; set; } = 7;
}
