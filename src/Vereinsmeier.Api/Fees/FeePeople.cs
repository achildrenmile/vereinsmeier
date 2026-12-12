using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Documents;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Fees;

/// <param name="Pause">Dunning pause in force today.</param>
public sealed record FeePersonDto(Guid MemberId, int? Number, string Name, bool WithoutEmail, PauseDto? Pause);

/// <summary>What the Kassier needs to know about the people behind the claims, without access to the member list.</summary>
public sealed class FeePeopleService(VereinsDb db, TimeProvider clock, IOptions<ClubOptions> club)
{
    private DateOnly Today => ClubTime.Today(clock);

    /// <summary>The people with a claim for the year.</summary>
    public async Task<List<FeePersonDto>> ForYearAsync(int year, CancellationToken ct = default)
    {
        var ids = db.FeeClaims.Where(c => c.Year == year).Select(c => c.MemberId);
        var pauses = (await DunningPauseService.InForce(db, Today).AsNoTracking().Where(p => ids.Contains(p.MemberId)).ToListAsync(ct)).ToDictionary(p => p.MemberId);
        return (await db.Members.AsNoTracking().Where(m => ids.Contains(m.Id)).OrderBy(m => m.Number).ToListAsync(ct))
            .Select(m => new FeePersonDto(m.Id, m.Number, m.FullName, string.IsNullOrWhiteSpace(m.Email),
                pauses.TryGetValue(m.Id, out var p) ? PauseDto.From(p) : null)).ToList();
    }

    /// <summary>The letters of everybody with an open claim and no e-mail address, as one PDF to print (UC-F-01).</summary>
    public async Task<byte[]> LettersAsync(int year, CancellationToken ct = default)
    {
        var letters = (await (
            from c in db.FeeClaims.AsNoTracking()
            join m in db.Members.AsNoTracking() on c.MemberId equals m.Id
            where c.Year == year && c.Status == ClaimStatus.Open && m.Status == MemberStatus.Active
            orderby m.Number
            select new { m, c }).ToListAsync(ct)).Where(x => string.IsNullOrWhiteSpace(x.m.Email)).Select(x => (x.m, x.c)).ToList();
        if (letters.Count == 0) throw new DomainException($"Für {year} gibt es keine offene Vorschreibung an ein Mitglied ohne E-Mail-Adresse.");
        return FeeNoticePdf.RenderAll(club.Value, letters, year, Today);
    }
}

public static class FeePeopleEndpoints
{
    public static IServiceCollection AddFeePeople(this IServiceCollection services) =>
        services.AddScoped<DunningPauseService>().AddScoped<FeePeopleService>();

    public static RouteGroupBuilder MapFeePeople(this RouteGroupBuilder api)
    {
        var fees = api.MapGroup("/fees").RequireAuthorization(Policies.Finance);
        fees.MapGet("/people", (int year, FeePeopleService s, CancellationToken ct) => s.ForYearAsync(year, ct));
        fees.MapGet("/runs/{year:int}/letters.pdf", async (int year, FeePeopleService s, CancellationToken ct) =>
            Results.File(await s.LettersAsync(year, ct), "application/pdf", $"Vorschreibungen-{year}-Briefe.pdf"));
        fees.MapPost("/members/{id:guid}/pause", (Guid id, PauseInput input, DunningPauseService s, CancellationToken ct) => s.StartAsync(id, input, ct));
        fees.MapPost("/members/{id:guid}/pause/end", async (Guid id, EndPauseInput input, DunningPauseService s, CancellationToken ct) =>
        {
            await s.EndAsync(id, input, ct);
            return Results.NoContent();
        });
        return api;
    }
}
