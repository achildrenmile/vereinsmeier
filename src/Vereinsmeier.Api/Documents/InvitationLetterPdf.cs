using System.Globalization;
using MigraDoc.DocumentObjectModel;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Documents;

/// <summary>Invitation to a general assembly as a letter, laid out like the fee notices; several letters in one file, each on a new page.</summary>
public static class InvitationLetterPdf
{
    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de-AT");

    /// <param name="text">The same text as in the mail, without the salutation.</param>
    public static byte[] Render(ClubOptions club, IReadOnlyList<Member> members, string subject, string text, DateOnly date)
    {
        var (doc, first) = DocumentBranding.NewDocument(club, subject);
        for (var i = 0; i < members.Count; i++) AddLetter(i == 0 ? first : DocumentBranding.AddSection(doc, club), club, members[i], subject, text, date);
        return DocumentBranding.Render(doc);
    }

    private static void AddLetter(Section section, ClubOptions club, Member member, string subject, string text, DateOnly date)
    {
        var address = section.AddParagraph();
        address.AddText(member.FullName);
        if (!string.IsNullOrWhiteSpace(member.Street)) { address.AddLineBreak(); address.AddText(member.Street); }
        if (!string.IsNullOrWhiteSpace(member.City)) { address.AddLineBreak(); address.AddText($"{member.PostalCode} {member.City}".Trim()); }
        address.Format.SpaceAfter = Unit.FromCentimeter(1);

        var dateLine = section.AddParagraph(date.ToString("d. MMMM yyyy", De));
        dateLine.Format.Alignment = ParagraphAlignment.Right;
        dateLine.Format.SpaceAfter = Unit.FromCentimeter(0.8);

        var title = section.AddParagraph(subject);
        title.Format.Font.Size = 13;
        title.Format.Font.Bold = true;
        title.Format.Font.Color = DocumentBranding.PrimaryColor(club);
        title.Format.SpaceAfter = Unit.FromCentimeter(0.5);

        section.AddParagraph($"Liebe/r {member.FirstName},").Format.SpaceAfter = Unit.FromPoint(8);
        foreach (var block in text.ReplaceLineEndings("\n").Split("\n\n"))
        {
            var p = section.AddParagraph();
            var lines = block.Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                if (i > 0) p.AddLineBreak();
                p.AddText(lines[i]);
            }
            p.Format.SpaceAfter = Unit.FromPoint(10);
        }
    }
}
