using System.Text.Json;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Members;

public sealed record EmailChangeInput(string Email);

/// <summary>UC-M-06 self-service (/api/me), account linking and the UC-M-07 retention preview.</summary>
public static class SelfServiceEndpoints
{
    public static RouteGroupBuilder MapSelfService(this RouteGroupBuilder api)
    {
        // Any signed-in account: link status and link request.
        var account = api.MapGroup("/me").RequireAuthorization();
        account.MapGet("/", async (HttpContext http, AccountLinkService links, VereinsDb db, CancellationToken ct) =>
        {
            if (AccountIdentity.From(http.User) is not { } who) return Results.Ok(new { link = (string?)null, member = (MyDataDto?)null });
            var link = await links.FindAsync(who.Subject, ct);
            var member = link is { Status: LinkStatus.Confirmed, MemberId: { } id } ? await db.Members.FindAsync([id], ct) : null;
            return Results.Ok(new
            {
                link = link?.Status.ToString(),
                email = who.Email,
                member = member is { AnonymisedAt: null } ? MyDataDto.From(member, link) : null,
            });
        });
        account.MapPost("/link-request", async (HttpContext http, AccountLinkService links, CancellationToken ct) =>
            AccountIdentity.From(http.User) is { } who
                ? Results.Ok(new { link = (await links.RequestAsync(who, ct)).Status.ToString() })
                : Results.UnprocessableEntity(new { error = "Der Zugang hat keine Kennung (sub)." }));

        // Linked members only; every endpoint works on the member resolved by the policy, never on an id from the request.
        var me = api.MapGroup("/me").RequireAuthorization(Policies.LinkedMember);
        me.MapPut("/contact", async (HttpContext http, ContactInput input, SelfService s, AccountLinkService links, CancellationToken ct) =>
        {
            var member = await s.UpdateContactAsync(LinkedMemberHandler.Member(http), input, ct);
            return MyDataDto.From(member, await links.FindAsync(AccountIdentity.From(http.User)!.Subject, ct));
        });
        me.MapPost("/email-change", async (HttpContext http, EmailChangeInput input, AccountLinkService links, CancellationToken ct) =>
        {
            var link = await links.FindAsync(AccountIdentity.From(http.User)!.Subject, ct);
            await links.RequestEmailChangeAsync(link!, LinkedMemberHandler.Member(http), input.Email, ct);
            return Results.NoContent();
        });
        me.MapGet("/claims", (HttpContext http, SelfService s, CancellationToken ct) => s.ClaimsAsync(LinkedMemberHandler.Member(http), ct));
        me.MapGet("/claims/{id:guid}/notice.pdf", async (Guid id, HttpContext http, SelfService s, IOptions<ClubOptions> club, TimeProvider clock, CancellationToken ct) =>
        {
            var member = LinkedMemberHandler.Member(http);
            if (await s.ClaimAsync(member, id, ct) is not { } c) return Results.NotFound();
            var pdf = Documents.FeeNoticePdf.Render(club.Value, member, c, DateOnly.FromDateTime(clock.GetLocalNow().DateTime), null);
            return Results.File(pdf, "application/pdf", $"Beitrag-{c.Year}-{c.Reference}.pdf");
        });
        me.MapGet("/loans", (HttpContext http, SelfService s, CancellationToken ct) => s.LoansAsync(LinkedMemberHandler.Member(http), ct));
        me.MapGet("/export", async (HttpContext http, SelfService s, TimeProvider clock, IOptions<JsonOptions> json, CancellationToken ct) =>
        {
            var data = await s.ExportAsync(LinkedMemberHandler.Member(http), ct);
            var options = new JsonSerializerOptions(json.Value.SerializerOptions) { WriteIndented = true };
            var bytes = JsonSerializer.SerializeToUtf8Bytes(data, options);
            return Results.File(bytes, "application/json", $"datenauskunft-{DateOnly.FromDateTime(clock.GetLocalNow().DateTime):yyyy-MM-dd}.json");
        });

        // Präsidium: confirm links and email changes once.
        var admin = api.MapGroup("/account-links").RequireAuthorization(Policies.Praesidium);
        admin.MapGet("/pending", (AccountLinkService s, CancellationToken ct) => s.PendingAsync(ct));
        admin.MapPost("/{id:guid}/confirm", async (Guid id, ConfirmLinkInput input, AccountLinkService s, CancellationToken ct) =>
            new { status = (await s.ConfirmAsync(id, input.MemberId, ct)).Status.ToString() });
        admin.MapPost("/{id:guid}/reject", async (Guid id, AccountLinkService s, CancellationToken ct) =>
            new { status = (await s.RejectAsync(id, ct)).Status.ToString() });
        admin.MapPost("/{id:guid}/email-change/confirm", async (Guid id, AccountLinkService s, CancellationToken ct) =>
            MemberDto.From(await s.ConfirmEmailChangeAsync(id, ct)));
        admin.MapPost("/{id:guid}/email-change/reject", async (Guid id, AccountLinkService s, CancellationToken ct) =>
        {
            await s.RejectEmailChangeAsync(id, ct);
            return Results.NoContent();
        });

        // UC-M-07: what the daily retention job anonymises (today and within the next days).
        api.MapGet("/retention/preview", (RetentionService s, int? days, CancellationToken ct) => s.PreviewAsync(days ?? 0, ct))
            .RequireAuthorization(Policies.Praesidium);
        return api;
    }
}
