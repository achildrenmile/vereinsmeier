using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Tests;

public class MailTemplatePlaceholderTests
{
    private static ClubSettingsInput Valid(ClubOptions o) =>
        new(o.Name, "AT61 1904 3002 3457 3201", "BKAUATWW", 100m, o.FeeCategories, o.DunningLevels, new MailTemplateOptions());

    [Fact]
    public void Unknown_reports_malformed_placeholders_verbatim()
    {
        var allowed = MailTemplate.Placeholders["FeeNotice"];
        Assert.Contains("Vorname", MailTemplate.Unknown("Hallo {Vorname}", allowed));
        Assert.Contains(" vorname ", MailTemplate.Unknown("Hallo { vorname }", allowed));
        Assert.Empty(MailTemplate.Unknown("Hallo {vorname}", allowed));

        var o = new ClubOptions();
        Assert.Contains(SettingsService.Validate(Valid(o) with { MailTemplates = new MailTemplateOptions { FeeNoticeBody = "Hallo {Vorname}" } }),
            e => e.Contains("{Vorname}"));
        Assert.Contains(SettingsService.Validate(Valid(o) with { MailTemplates = new MailTemplateOptions { FeeNoticeBody = "Hallo { vorname }" } }),
            e => e.Contains("{ vorname }"));
        Assert.Empty(SettingsService.Validate(Valid(o) with { MailTemplates = new MailTemplateOptions { FeeNoticeBody = "Hallo {vorname}" } }));
    }
}