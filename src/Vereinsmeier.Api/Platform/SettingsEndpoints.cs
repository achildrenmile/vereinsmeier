using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Members;

namespace Vereinsmeier.Api.Platform;

public sealed record OutboxMailDto(Guid Id, DateTimeOffset CreatedAt, string To, string Subject, string? Kind, string Status,
    int Attempts, DateTimeOffset NextAttemptAt, string? LastError, DateTimeOffset? SentAt);

/// <summary>Club settings and the mail outbox. Präsidium only; the technical admin role has no access (ADR 0007).</summary>
public static class SettingsEndpoints
{
    public static RouteGroupBuilder MapSettings(this RouteGroupBuilder api)
    {
        var settings = api.MapGroup("/settings").RequireAuthorization(Policies.Praesidium);
        settings.MapGet("/", (SettingsService s, CancellationToken ct) => s.GetAsync(ct));
        settings.MapPut("/", (ClubSettingsInput input, SettingsService s, CancellationToken ct) => s.SaveAsync(input, ct));
        settings.MapDelete("/", async (SettingsService s, CancellationToken ct) =>
        {
            await s.ResetAsync(ct);
            return Results.NoContent();
        });

        var outbox = api.MapGroup("/mail-outbox").RequireAuthorization(Policies.Praesidium);
        outbox.MapGet("/", async (VereinsDb db, OutboxStatus? status, int? take, CancellationToken ct) =>
            (await db.OutboxMails.AsNoTracking()
                .Where(m => status == null ? m.Status != OutboxStatus.Sent : m.Status == status)
                .OrderByDescending(m => m.CreatedAt).Take(Math.Clamp(take ?? 100, 1, 500)).ToListAsync(ct))
            .Select(m => new OutboxMailDto(m.Id, m.CreatedAt, m.To, m.Subject, m.Kind, m.Status.ToString(), m.Attempts, m.NextAttemptAt, m.LastError, m.SentAt)));
        outbox.MapPost("/{id:guid}/retry", async (Guid id, MailOutbox o, CancellationToken ct) =>
        {
            var m = await o.RetryAsync(id, ct);
            return new OutboxMailDto(m.Id, m.CreatedAt, m.To, m.Subject, m.Kind, m.Status.ToString(), m.Attempts, m.NextAttemptAt, m.LastError, m.SentAt);
        });
        // To the signed-in account only: whether mails of the app arrive, before the online application is opened (UC-M-01).
        outbox.MapPost("/test", async (HttpContext http, MailOutbox o, CancellationToken ct) => new { to = await o.QueueTestAsync(AccountIdentity.From(http.User), ct) });
        return api;
    }
}
