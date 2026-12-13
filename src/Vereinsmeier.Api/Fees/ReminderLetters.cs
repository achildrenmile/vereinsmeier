using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Documents;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Fees;

/// <param name="DueSince">Day from which this level was due.</param>
public sealed record ReminderLetterDto(Guid ClaimId, Guid MemberId, int? Number, string Name, string Reference, decimal Outstanding, int Level, string Label, DateOnly DueSince);

public sealed record ReminderLetterRef(Guid ClaimId, int Level);

/// <param name="Date">Day on which the letters were handed over or posted.</param>
public sealed record ReminderLettersInput(DateOnly Date, List<ReminderLetterRef>? Letters);

/// <summary>
/// Printed reminders for members without an e-mail address (UC-F-03). The daily job sends only mails; a letter counts
/// from the day on which a person delivered it.
/// </summary>
public sealed class ReminderLetterService(VereinsDb db, TimeProvider clock, IOptions<ClubOptions> club, ICurrentActor actor)
{
    private DateOnly Today => ClubTime.Today(clock);

    private async Task<List<(Member Member, DunningAction Action)>> DueAsync(DateOnly day, CancellationToken ct)
    {
        var members = await db.Members.AsNoTracking().Where(m => m.Email.Trim() == "").ToDictionaryAsync(m => m.Id, ct);
        var ids = members.Keys.ToList();
        var claims = await db.FeeClaims.Where(c => ids.Contains(c.MemberId) && c.Status == ClaimStatus.Open && c.NotifiedOn != null).ToListAsync(ct);
        return Dunning.Due(claims, day, club.Value, await Dunning.SkipAsync(db, Today, ct))
            .Select(a => (members[a.Claim.MemberId], a)).OrderBy(x => x.Item1.Number).ThenBy(x => x.a.Claim.Year).ToList();
    }

    public async Task<List<ReminderLetterDto>> ListAsync(CancellationToken ct = default) =>
        (await DueAsync(Today, ct)).Select(x => new ReminderLetterDto(x.Action.Claim.Id, x.Member.Id, x.Member.Number, x.Member.FullName, x.Action.Claim.Reference,
            x.Action.Claim.Outstanding, x.Action.Level.Level, x.Action.Level.Label, Dunning.After(Dunning.Start(x.Action.Claim), x.Action.Level))).ToList();

    public async Task<byte[]> PdfAsync(CancellationToken ct = default)
    {
        var due = await DueAsync(Today, ct);
        if (due.Count == 0) throw new DomainException("Derzeit ist kein Erinnerungsbrief fällig.");
        return FeeNoticePdf.RenderAll(club.Value, due.Select(x => (x.Member, x.Action.Claim, (DunningLevelOption?)x.Action.Level)).ToList(), "Erinnerungsbriefe", Today);
    }

    /// <summary>Records the real day of delivery. The next periods count from it, so it cannot lie before the day the letter was due.</summary>
    public async Task<int> DeliveredAsync(ReminderLettersInput input, CancellationToken ct = default)
    {
        if (input.Date > Today) throw new DomainException("Das Datum der Zustellung darf nicht in der Zukunft liegen.");
        var letters = (input.Letters ?? []).Distinct().ToList();
        if (letters.Count == 0 || letters.DistinctBy(l => l.ClaimId).Count() != letters.Count) throw new DomainException("Bitte je Forderung genau einen Brief auswählen.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Two people who record the same letters: the second one waits and then finds nothing left.
        await db.Database.ExecuteSqlAsync($"SELECT 1 FROM fee_claims WHERE id = ANY({letters.Select(l => l.ClaimId).ToArray()}) ORDER BY id FOR UPDATE", ct);
        var due = (await DueAsync(Today, ct)).ToDictionary(x => x.Action.Claim.Id, x => x.Action);
        var onDay = (await DueAsync(input.Date, ct)).ToDictionary(x => x.Action.Claim.Id, x => x.Action);
        foreach (var l in letters)
        {
            // A letter printed yesterday may have a lower level than the one due today; what counts is what was delivered.
            if (!due.ContainsKey(l.ClaimId)) throw new DomainException("Diese Erinnerungsbriefe sind nicht mehr fällig. Bitte die Seite neu laden.");
            if (!onDay.TryGetValue(l.ClaimId, out var action) || action.Level.Level < l.Level)
                throw new DomainException($"Der Brief {due[l.ClaimId].Claim.Reference} war am {input.Date:dd.MM.yyyy} noch nicht fällig. Bitte das Datum prüfen.");
            var level = club.Value.DunningLevels.FirstOrDefault(x => x.Level == l.Level && x.Level > action.Claim.DunningLevel)
                ?? throw new DomainException("Diese Mahnstufe gibt es nicht oder sie ist schon vermerkt. Bitte die Seite neu laden.");
            Dunning.Record(db, action with { Level = level }, input.Date, byLetter: true, clock.GetUtcNow(), actor.Name);
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return letters.Count;
    }
}

public static class ReminderLetterEndpoints
{
    public static RouteGroupBuilder MapReminderLetters(this RouteGroupBuilder api)
    {
        var g = api.MapGroup("/fees/reminder-letters").RequireAuthorization(Policies.Finance);
        g.MapGet("", (ReminderLetterService s, CancellationToken ct) => s.ListAsync(ct));
        g.MapPost("/delivered", async (ReminderLettersInput input, ReminderLetterService s, CancellationToken ct) => new { marked = await s.DeliveredAsync(input, ct) });
        api.MapGet("/fees/reminder-letters.pdf", async (ReminderLetterService s, CancellationToken ct) =>
            Results.File(await s.PdfAsync(ct), "application/pdf", "Erinnerungsbriefe.pdf")).RequireAuthorization(Policies.Finance);
        return api;
    }
}
