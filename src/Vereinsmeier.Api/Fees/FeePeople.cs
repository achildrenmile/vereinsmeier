using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Documents;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Fees;

/// <param name="LeftOn">The person has left; no reminders are sent any more.</param>
/// <param name="Pause">Dunning pause in force today.</param>
public sealed record FeePersonDto(Guid MemberId, int? Number, string Name, bool WithoutEmail, PauseDto? Pause, bool Left, DateOnly? LeftOn);

/// <summary>A suggestion only: a person opens the member, picks a resolution and ends the membership (UC-M-05).</summary>
public sealed record TerminationSuggestionDto(Guid ClaimId, Guid MemberId, int? Number, string Name, string Reference, decimal Outstanding, DateOnly DueDate);

/// <summary>Open claims of a year whose notice was never sent (mail) or delivered (letter).</summary>
public sealed record UnsentNoticesDto(int Year, int Mails, int Letters, decimal Outstanding);

/// <param name="Date">Day on which the letters were handed over or posted.</param>
public sealed record LettersDeliveredInput(DateOnly Date, List<Guid>? ClaimIds);

/// <summary>What the Kassier needs to know about the people behind the claims, without access to the member list.</summary>
public sealed class FeePeopleService(VereinsDb db, FeeService fees, TimeProvider clock, IOptions<ClubOptions> club)
{
    private DateOnly Today => ClubTime.Today(clock);

    /// <summary>The people with a claim for the year.</summary>
    public async Task<List<FeePersonDto>> ForYearAsync(int year, CancellationToken ct = default)
    {
        var ids = db.FeeClaims.Where(c => c.Year == year).Select(c => c.MemberId);
        var pauses = (await DunningPauseService.InForce(db, Today).AsNoTracking().Where(p => ids.Contains(p.MemberId)).ToListAsync(ct)).ToDictionary(p => p.MemberId);
        return (await db.Members.AsNoTracking().Where(m => ids.Contains(m.Id)).OrderBy(m => m.Number).ToListAsync(ct))
            .Select(m => new FeePersonDto(m.Id, m.Number, m.FullName, string.IsNullOrWhiteSpace(m.Email),
                pauses.TryGetValue(m.Id, out var p) ? PauseDto.From(p) : null, m.Status == MemberStatus.Left, m.ExitDate)).ToList();
    }

    public async Task<List<TerminationSuggestionDto>> TerminationSuggestionsAsync(CancellationToken ct = default)
    {
        var claims = await fees.TerminationSuggestionsAsync(Today, ct);
        var ids = claims.Select(c => c.MemberId).ToList();
        var members = await db.Members.AsNoTracking().Where(m => ids.Contains(m.Id)).ToDictionaryAsync(m => m.Id, ct);
        return claims.OrderBy(c => c.DueDate).ThenBy(c => c.Reference)
            .Select(c => new TerminationSuggestionDto(c.Id, c.MemberId, members.GetValueOrDefault(c.MemberId)?.Number, members.GetValueOrDefault(c.MemberId)?.FullName ?? "",
                c.Reference, c.Outstanding, c.DueDate)).ToList();
    }

    /// <summary>Per year what still has to be sent. No reminder goes out for these claims and no period runs (UC-F-03).</summary>
    public async Task<List<UnsentNoticesDto>> UnsentAsync(CancellationToken ct = default)
    {
        var today = Today;
        return (await (from c in db.FeeClaims.AsNoTracking() join m in db.Members.AsNoTracking() on c.MemberId equals m.Id
            where c.Status == ClaimStatus.Open && m.Status != MemberStatus.Left && (m.ExitDate == null || m.ExitDate > today) && c.NotifiedOn == null && c.Amount > c.PaidAmount select new { c, Letter = m.Email.Trim() == "" }).ToListAsync(ct))
        .GroupBy(x => x.c.Year).OrderBy(g => g.Key).Select(g => new UnsentNoticesDto(g.Key, g.Count(x => !x.Letter), g.Count(x => x.Letter), g.Sum(x => x.c.Outstanding))).ToList();
    }

    /// <summary>The letters of everybody with an open claim and no e-mail address, as one PDF to print (UC-F-01).</summary>
    public async Task<byte[]> LettersAsync(int year, CancellationToken ct = default)
    {
        var today = Today;
        var letters = (await (
            from c in db.FeeClaims.AsNoTracking()
            join m in db.Members.AsNoTracking() on c.MemberId equals m.Id
            where c.Year == year && c.Status == ClaimStatus.Open && m.Status == MemberStatus.Active && (m.ExitDate == null || m.ExitDate > today)
            orderby m.Number
            select new { m, c }).ToListAsync(ct)).Where(x => string.IsNullOrWhiteSpace(x.m.Email)).Select(x => (x.m, x.c)).ToList();
        if (letters.Count == 0) throw new DomainException($"Für {year} gibt es keine offene Vorschreibung an ein Mitglied ohne E-Mail-Adresse.");
        return FeeNoticePdf.RenderAll(club.Value, letters, year, Today);
    }

    /// <summary>
    /// Notes that the printed letters went out, like a sent mail (UC-F-01). A claim that is already marked keeps its date.
    /// Returns the number of claims marked.
    /// </summary>
    public async Task<int> MarkLettersAsync(int year, LettersDeliveredInput input, CancellationToken ct = default)
    {
        if (input.Date > Today) throw new DomainException("Das Datum der Zustellung darf nicht in der Zukunft liegen.");
        if (input.Date < Today.AddYears(-1)) throw new DomainException("Das Datum der Zustellung liegt mehr als ein Jahr zurück. Bitte das Jahr prüfen.");
        var ids = (input.ClaimIds ?? []).Distinct().ToList();
        var claims = await (from c in db.FeeClaims join m in db.Members on c.MemberId equals m.Id
            where ids.Contains(c.Id) && c.Year == year && c.Status == ClaimStatus.Open && m.Email.Trim() == "" select c).ToListAsync(ct);
        if (ids.Count == 0 || claims.Count != ids.Count)
            throw new DomainException("Als Brief vermerkt werden nur offene Beiträge von Mitgliedern ohne E-Mail-Adresse. Bitte die Seite neu laden.");
        var marked = 0;
        foreach (var c in claims.Where(c => c.NotifiedOn is null))
        {
            (c.NotifiedOn, c.NotifiedByLetter, c.UnreachedReportedAt) = (input.Date, true, null);
            marked++;
        }
        await db.SaveChangesAsync(ct);
        return marked;
    }
}

public static class FeePeopleEndpoints
{
    public static IServiceCollection AddFeePeople(this IServiceCollection services) =>
        services.AddScoped<DunningPauseService>().AddScoped<ClaimWriteOffService>().AddScoped<FeePeopleService>().AddScoped<ReminderLetterService>().AddScoped<ArrearsService>()
            .AddScoped<Applications.IDailyMemberJob, ArrearsReportJob>();

    public static RouteGroupBuilder MapFeePeople(this RouteGroupBuilder api)
    {
        var fees = api.MapGroup("/fees").RequireAuthorization(Policies.Finance);
        fees.MapGet("/people", (int year, FeePeopleService s, CancellationToken ct) => s.ForYearAsync(year, ct));
        fees.MapGet("/mail-failures", (FeeNotifier n, CancellationToken ct) => n.FailuresAsync(ct));
        fees.MapGet("/unsent-notices", (FeePeopleService s, CancellationToken ct) => s.UnsentAsync(ct));
        fees.MapGet("/termination-suggestions", (FeePeopleService s, CancellationToken ct) => s.TerminationSuggestionsAsync(ct));
        fees.MapGet("/runs/{year:int}/letters.pdf", async (int year, FeePeopleService s, CancellationToken ct) =>
            Results.File(await s.LettersAsync(year, ct), "application/pdf", $"Vorschreibungen-{year}-Briefe.pdf"));
        fees.MapPost("/runs/{year:int}/letters/delivered", async (int year, LettersDeliveredInput input, FeePeopleService s, CancellationToken ct) =>
            new { marked = await s.MarkLettersAsync(year, input, ct) });
        fees.MapPost("/members/{id:guid}/pause", (Guid id, PauseInput input, DunningPauseService s, CancellationToken ct) => s.StartAsync(id, input, ct));
        fees.MapPost("/members/{id:guid}/pause/end", async (Guid id, EndPauseInput input, DunningPauseService s, CancellationToken ct) =>
        {
            await s.EndAsync(id, input, ct);
            return Results.NoContent();
        });
        return api.MapReminderLetters().MapClaimWriteOffs();
    }
}
