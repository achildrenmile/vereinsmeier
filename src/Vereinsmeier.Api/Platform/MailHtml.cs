using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using MigraDoc.DocumentObjectModel;
using Vereinsmeier.Api.Documents;

namespace Vereinsmeier.Api.Platform;

/// <summary>
/// HTML alternative for a plain text mail (UC-D-01): club name, logo and colour around the escaped text.
/// Tables and inline styles only, because mail clients ignore most other CSS; nothing is loaded from the network.
/// </summary>
public static partial class MailHtml
{
    private const string Ink = "#2b2b2b";

    [GeneratedRegex("""https?://[^\s<>"„“”]+""", RegexOptions.IgnoreCase)]
    private static partial Regex Link();

    /// <param name="logoCid">Content id of the inline logo (left of the name); null: no logo.</param>
    /// <param name="emblemCid">Content id of the inline emblem (right of the name); null: none.</param>
    public static string Render(string subject, string text, ClubOptions club, string? logoCid, string? emblemCid = null)
    {
        var color = DocumentBranding.PrimaryColor(club);
        var brand = $"#{color.R:x2}{color.G:x2}{color.B:x2}";
        // Text in the club colour only where it is readable on white (WCAG AA).
        var strong = ContrastOnWhite(color) >= 4.5 ? brand : Ink;
        var name = WebUtility.HtmlEncode(club.Name);
        // Both images are decorative (the name is text), so they have no alt text and the mail reads the same without them.
        var logo = logoCid is null ? "" :
            $"""<td width="1" valign="middle" style="width:1%;white-space:nowrap;padding-right:12px;vertical-align:middle;"><img src="cid:{logoCid}" alt="" height="48" style="display:block;height:48px;width:auto;border:0;"></td>""";
        var emblem = emblemCid is null ? "" :
            $"""<td width="1" align="right" valign="middle" style="width:1%;white-space:nowrap;text-align:right;padding-left:12px;vertical-align:middle;"><img src="cid:{emblemCid}" alt="" height="48" style="display:block;height:48px;width:auto;border:0;"></td>""";
        var align = emblemCid is null ? "left" : "center";
        return $"""
            <!DOCTYPE html>
            <html lang="de">
            <head>
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <title>{WebUtility.HtmlEncode(subject)}</title>
            </head>
            <body style="margin:0;padding:0;background-color:#f4f4f4;">
            <table role="presentation" width="100%" cellpadding="0" cellspacing="0" border="0" bgcolor="#f4f4f4">
            <tr><td align="center" style="padding:24px 12px;">
            <table role="presentation" width="600" cellpadding="0" cellspacing="0" border="0" bgcolor="#ffffff" style="width:100%;max-width:600px;border-top:4px solid {brand};">
            <tr><td style="padding:20px 24px 0 24px;">
            <table role="presentation" width="100%" cellpadding="0" cellspacing="0" border="0"><tr>{logo}<td width="100%" align="{align}" valign="middle" style="width:100%;text-align:{align};vertical-align:middle;font-family:Arial,Helvetica,sans-serif;font-size:18px;font-weight:bold;color:{strong};">{name}</td>{emblem}</tr></table>
            </td></tr>
            <tr><td style="padding:20px 24px 24px 24px;font-family:Arial,Helvetica,sans-serif;font-size:15px;line-height:1.5;color:{Ink};word-break:break-word;">
            {Body(text, strong)}
            </td></tr>
            </table>
            </td></tr>
            </table>
            </body>
            </html>
            """;
    }

    private static string Body(string text, string linkColor)
    {
        var html = new StringBuilder();
        var pos = 0;
        foreach (Match m in Link().Matches(text))
        {
            var url = TrimEnd(m.Value);
            html.Append(Encode(text[pos..m.Index]));
            html.Append($"""<a href="{WebUtility.HtmlEncode(url)}" style="color:{linkColor};">{WebUtility.HtmlEncode(url)}</a>""");
            pos = m.Index + url.Length;
        }
        return html.Append(Encode(text[pos..])).ToString();
    }

    /// <summary>Punctuation after a link belongs to the sentence; a closing bracket only if the link has no opening one.</summary>
    private static string TrimEnd(string url)
    {
        while (url.Length > 0 && (".,;:!?'*".Contains(url[^1]) || (url[^1] == ')' && !url.Contains('(')))) url = url[..^1];
        return url;
    }

    private static string Encode(string s) =>
        WebUtility.HtmlEncode(s.ReplaceLineEndings("\n")).Replace("  ", "&nbsp; ").Replace("\n", "<br>\n");

    private static double ContrastOnWhite(Color c)
    {
        static double Linear(uint v) => v / 255.0 is var s && s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        return 1.05 / (0.2126 * Linear(c.R) + 0.7152 * Linear(c.G) + 0.0722 * Linear(c.B) + 0.05);
    }
}
