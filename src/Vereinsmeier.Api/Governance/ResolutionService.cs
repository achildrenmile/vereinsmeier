using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Governance;

public sealed record ResolutionInput(ResolutionBody Body, string Title, string Text, int Yes, int No, int Abstain, bool? ChairVotedYes);

public sealed class ResolutionService(VereinsDb db, TimeProvider clock)
{
    /// <summary>Records a resolution with today's date and the next number of the year. No backdating.</summary>
    public async Task<Resolution> RecordAsync(ResolutionInput input, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(input.Title)) throw new DomainException("Titel ist Pflicht.");
        if (input.Yes < 0 || input.No < 0 || input.Abstain < 0) throw new DomainException("Stimmen dürfen nicht negativ sein.");
        var today = DateOnly.FromDateTime(clock.GetLocalNow().DateTime);
        var (outcome, casting) = Voting.Decide(input.Yes, input.No, input.ChairVotedYes);
        var yearStart = new DateOnly(today.Year, 1, 1);
        var next = (await db.Resolutions
            .Where(r => r.Body == input.Body && r.Date >= yearStart)
            .MaxAsync(r => (int?)r.Number, ct) ?? 0) + 1;

        var r = new Resolution
        {
            Body = input.Body, Date = today, Number = next, Title = input.Title.Trim(), Text = input.Text,
            Yes = input.Yes, No = input.No, Abstain = input.Abstain, Outcome = outcome, CastingVoteUsed = casting,
        };
        db.Resolutions.Add(r);
        await db.SaveChangesAsync(ct);
        return r;
    }
}
