using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.CircularMails;

/// <summary>UC-N-01. Präsidium only, except the own mail settings of a member and the link in the mails.</summary>
public static class CircularMailEndpoints
{
    /// <summary>A link token has at most 4000 characters.</summary>
    public const int MaxLinkRequestBytes = 8 * 1024;
    public const int MaxUploadRequestBytes = 30 * 1024 * 1024;

    public static IServiceCollection AddCircularMails(this IServiceCollection services) => services
        .AddSingleton<MailPreferenceLinks>()
        .AddScoped<CircularMailService>()
        .AddScoped<MailPreferences>()
        .AddScoped<IDailyMemberJob, CircularMailDeletionJob>();

    public static RouteGroupBuilder MapCircularMails(this RouteGroupBuilder api)
    {
        var g = api.MapGroup("/circular-mails").RequireAuthorization(Policies.Praesidium);
        g.MapGet("/", (CircularMailService s, CancellationToken ct) => s.ListAsync(ct));
        g.MapGet("/options", (ClaimsPrincipal user, CircularMailService s, CancellationToken ct) =>
            s.OptionsAsync(AccountIdentity.From(user) is { EmailVerified: true } who ? who.Email : null, ct));
        g.MapPost("/", (CircularMailInput input, CircularMailService s, CancellationToken ct) => s.CreateAsync(input, ct));
        g.MapGet("/{id:guid}", async (Guid id, CircularMailService s, CancellationToken ct) => await s.GetAsync(id, ct) is { } dto ? Results.Ok(dto) : Results.NotFound());
        g.MapPut("/{id:guid}", (Guid id, CircularMailInput input, CircularMailService s, CancellationToken ct) => s.UpdateAsync(id, input, ct));
        g.MapDelete("/{id:guid}", async (Guid id, CircularMailService s, CancellationToken ct) =>
        {
            await s.DeleteAsync(id, ct);
            return Results.NoContent();
        });
        // Larger than the limit of all attachments, so that a file that is too large gets the answer of the service.
        g.MapPost("/{id:guid}/attachments", async (Guid id, IFormFile file, CircularMailService s, IOptions<MailOptions> mail, CancellationToken ct) =>
        {
            if (file.Length > mail.Value.CircularAttachmentBytes) throw new DomainException($"Die Datei ist zu groß. Alle Anhänge zusammen dürfen höchstens {mail.Value.CircularAttachmentsMaxMb} MB haben.");
            using var ms = new MemoryStream();
            await file.CopyToAsync(ms, ct);
            return await s.AddAttachmentAsync(id, file.FileName, ms.ToArray(), ct);
        }).DisableAntiforgery().WithMetadata(new RequestSizeLimitAttribute(MaxUploadRequestBytes));
        g.MapDelete("/{id:guid}/attachments/{attachment:guid}", (Guid id, Guid attachment, CircularMailService s, CancellationToken ct) => s.RemoveAttachmentAsync(id, attachment, ct));
        g.MapGet("/{id:guid}/attachments/{attachment:guid}", async (Guid id, Guid attachment, CircularMailService s, CancellationToken ct) =>
            await s.AttachmentAsync(id, attachment, ct) is { } a ? Results.File(a.Content, a.ContentType, a.Name) : Results.NotFound());
        g.MapGet("/{id:guid}/preview", (Guid id, CircularMailService s, CancellationToken ct) => s.PreviewAsync(id, ct));
        g.MapPost("/{id:guid}/test", async (Guid id, ClaimsPrincipal user, CircularMailService s, CancellationToken ct) =>
            new { to = await s.SendTestAsync(id, AccountIdentity.From(user), user.FindFirst("given_name")?.Value, ct) });
        g.MapPost("/{id:guid}/send", (Guid id, SendInput input, CircularMailService s, CancellationToken ct) => s.SendAsync(id, input, ct));
        g.MapGet("/{id:guid}/recipients", (Guid id, CircularMailService s, CancellationToken ct) => s.RecipientsAsync(id, ct));
        g.MapPost("/{id:guid}/resend", (Guid id, ResendInput input, CircularMailService s, CancellationToken ct) => s.ResendAsync(id, input, ct));
        g.MapPost("/{id:guid}/stop", (Guid id, CircularMailService s, CancellationToken ct) => s.StopAsync(id, ct));

        var me = api.MapGroup("/me/mail-preferences").RequireAuthorization(Policies.LinkedMember);
        me.MapGet("/", (HttpContext http, MailPreferences p, CancellationToken ct) => p.GetAsync(LinkedMemberHandler.Member(http), ct));
        me.MapPut("/information", (HttpContext http, InformationMailsInput input, MailPreferences p, CancellationToken ct) =>
            p.SetInformationAsync(LinkedMemberHandler.Member(http), input.Wanted, ct));
        me.MapPut("/advertising", (HttpContext http, AdvertisingInput input, MailPreferences p, CancellationToken ct) =>
            p.SetAdvertisingAsync(LinkedMemberHandler.Member(http), input, ct));

        // Without login. Opening the link changes nothing, because mail scanners open links; the page asks for a click.
        var link = api.MapGroup("/mail-preferences").AllowAnonymous().RequireRateLimiting(RateLimits.MailPreferences)
            .WithMetadata(new RequestSizeLimitAttribute(MaxLinkRequestBytes));
        link.MapPost("/link", (TokenInput input, MailPreferences p, CancellationToken ct) => p.DescribeAsync(input.Token, ct));
        link.MapPost("/stop", (TokenInput input, MailPreferences p, CancellationToken ct) => p.StopAsync(input.Token, ct));
        return api;
    }
}
