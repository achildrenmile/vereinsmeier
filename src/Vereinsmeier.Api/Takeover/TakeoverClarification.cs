using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Takeover;

public sealed record DecisionInput(TakeoverStatus Status, string? Note);

/// <param name="Value">The chosen or typed value; null or empty: leave the field empty. Address: "street\npostal code\ncity".</param>
public sealed record ChoiceInput(string? Value);

public sealed record MembershipInput(MemberType MemberType, DateOnly? ExemptionProofUntil, Guid? HouseholdPersonId, Guid? HouseholdMemberId);

public sealed record PairInput(Guid PersonId, TakeoverTarget Target, Guid TargetId);

/// <summary>UC-T-02 and UC-T-03: what the Präsidium decides about staged persons. Nothing here touches a member record.</summary>
public sealed class TakeoverClarification(VereinsDb db, IOptions<ClubOptions> club, ICurrentActor actor, TimeProvider clock)
{
    private const int MaxNote = 2000;

    private DateOnly Today => DateOnly.FromDateTime(clock.GetLocalNow().DateTime);

    private Task ChangeAsync(Guid personId, Func<TakeoverState, TakeoverPerson, Task> change, CancellationToken ct) => TakeoverModel.LockedAsync(db, async () =>
    {
        var state = await TakeoverState.LoadAsync(db, club.Value, ct);
        await change(state, state.RequireRoot(personId));
    }, ct);

    public Task DecideAsync(Guid personId, DecisionInput input, CancellationToken ct = default) => ChangeAsync(personId, async (state, p) =>
    {
        if (input.Status is not (TakeoverStatus.Open or TakeoverStatus.Member or TakeoverStatus.NotMember)) throw new DomainException("Unbekannte Entscheidung.");
        var note = input.Note?.Trim() ?? "";
        if (note.Length > MaxNote) throw new DomainException($"Die Notiz ist zu lang (höchstens {MaxNote} Zeichen).");
        if (input.Status == TakeoverStatus.NotMember && state.MemberOf(p) is { Status: MemberStatus.Active })
            throw new DomainException("Diese Person ist mit einem aktiven Mitglied verknüpft. Ein Austritt wird unter „Mitglieder“ erfasst.");
        p.Note = note == "" ? null : note;
        if (p.Status != input.Status)
        {
            p.Status = input.Status;
            p.DecidedAt = input.Status == TakeoverStatus.Open ? null : clock.GetUtcNow();
            p.DecidedBy = input.Status == TakeoverStatus.Open ? null : actor.Name;
        }
        if (input.Status == TakeoverStatus.NotMember) await TakeoverCleanup.RevokeAsync(db, state.InvitationsOf(p), clock.GetUtcNow(), ct);
    }, ct);

    public Task ChooseAsync(Guid personId, TakeoverField field, ChoiceInput input, CancellationToken ct = default) => ChangeAsync(personId, (state, p) =>
    {
        var value = Validated(field, input.Value);
        if (state.MemberOf(p) is { } member && (field == TakeoverField.FeeCategory || (field == TakeoverField.EntryDate && member.EntryDate is not null)))
            throw new DomainException("Dieses Feld eines bestehenden Mitglieds wird bei der Übernahme nicht geändert.");
        Choose(state, p, field, value);
        return Task.CompletedTask;
    }, ct);

    private void Choose(TakeoverState state, TakeoverPerson p, TakeoverField field, string value)
    {
        var choices = TakeoverState.Choices(p);
        choices[field] = new(value, clock.GetUtcNow(), actor.Name, state.Field(p, field).Values.Select(v => v.Key).Distinct().ToList());
        TakeoverState.SetChoices(p, choices);
    }

    /// <summary>Withdraws a choice; the values of the sources count again.</summary>
    public Task ResetChoiceAsync(Guid personId, TakeoverField field, CancellationToken ct = default) => ChangeAsync(personId, (state, p) =>
    {
        foreach (var x in state.Group(p))
        {
            var choices = TakeoverState.Choices(x);
            if (choices.Remove(field)) TakeoverState.SetChoices(x, choices);
        }
        return Task.CompletedTask;
    }, ct);

    private string Validated(TakeoverField field, string? input)
    {
        if (!TakeoverValues.Decided.Contains(field)) throw new DomainException("Dieses Feld kann nicht gewählt werden.");
        if (string.IsNullOrWhiteSpace(input)) return "";
        if (field == TakeoverField.Address)
        {
            var (street, postalCode, city) = TakeoverValues.AddressParts(input);
            if (street?.Length > 200 || postalCode?.Length > 10 || city?.Length > 100 || input.Replace("\n", "").Any(char.IsControl)) throw new DomainException("Die Adresse ist ungültig.");
            return TakeoverValues.Address(street, postalCode, city) ?? "";
        }
        if (input.Any(char.IsControl) || input.Trim().Length > 254) throw new DomainException($"{TakeoverValues.Label(field)} ist ungültig.");
        var cleaned = TakeoverValues.Clean(field, input, club.Value, Today, out var problem).GetValueOrDefault(field);
        return cleaned ?? throw new DomainException($"{TakeoverValues.Label(field)}: Die Angabe {problem ?? "ist ungültig"}.");
    }

    public Task SetMembershipAsync(Guid personId, MembershipInput input, CancellationToken ct = default) => ChangeAsync(personId, (state, p) =>
    {
        if (!Enum.IsDefined(input.MemberType)) throw new DomainException("Unbekannte Mitgliedsart.");
        if (input is { HouseholdPersonId: not null, HouseholdMemberId: not null }) throw new DomainException("Bitte nur eine Person als Hauptmitglied wählen.");
        if (input.HouseholdPersonId is { } headId)
        {
            var head = state.Persons.GetValueOrDefault(headId) ?? throw new DomainException("Das Hauptmitglied wurde nicht gefunden.");
            head = state.Root(head);
            if (head == p) throw new DomainException("Eine Person kann nicht ihr eigenes Hauptmitglied sein.");
            if (head.HouseholdPersonId is not null || head.HouseholdMemberId is not null) throw new DomainException("Das gewählte Hauptmitglied gehört selbst zu einem anderen Haushalt.");
            input = input with { HouseholdPersonId = head.Id };
        }
        if (input.HouseholdMemberId is { } memberId)
        {
            if (state.Members.GetValueOrDefault(memberId) is not { Status: MemberStatus.Active } head) throw new DomainException("Das Hauptmitglied muss ein aktives Mitglied sein.");
            if (head.HouseholdHeadId is not null) throw new DomainException("Das gewählte Hauptmitglied gehört selbst zu einem anderen Haushalt.");
        }
        if (input.HouseholdPersonId is not null || input.HouseholdMemberId is not null)
            if (state.Roots.Any(x => x.HouseholdPersonId is { } h && state.Persons.TryGetValue(h, out var head) && state.Root(head) == p))
                throw new DomainException("Andere Personen sind dieser Person als Hauptmitglied zugeordnet. Bitte löse das zuerst.");
        p.MemberType = input.MemberType;
        p.ExemptionProofUntil = input.ExemptionProofUntil;
        p.HouseholdPersonId = input.HouseholdPersonId;
        p.HouseholdMemberId = input.HouseholdMemberId;
        return Task.CompletedTask;
    }, ct);

    /// <summary>The person confirms: both are the same. Staged persons are merged, members and applications are linked.</summary>
    public Task ConfirmPairAsync(PairInput input, CancellationToken ct = default) => ChangeAsync(input.PersonId, async (state, p) =>
    {
        switch (input.Target)
        {
            case TakeoverTarget.Row:
                var other = state.RequireRoot(input.TargetId);
                if (other == p) throw new DomainException("Eine Person kann nicht mit sich selbst zusammengeführt werden.");
                if (p.MemberId is not null && other.MemberId is not null && p.MemberId != other.MemberId)
                    throw new DomainException("Die beiden Personen sind mit verschiedenen Mitgliedern verknüpft.");
                if (p.ApplicationId is not null && other.ApplicationId is not null && p.ApplicationId != other.ApplicationId)
                    throw new DomainException("Die beiden Personen sind mit verschiedenen Anträgen verknüpft.");
                await MergeAsync(state, p, other, ct);
                break;
            case TakeoverTarget.Member:
                if (!state.Members.ContainsKey(input.TargetId)) throw new DomainException("Mitglied nicht gefunden.");
                if (p.MemberId is not null) throw new DomainException("Die Person ist schon mit einem Mitglied verknüpft.");
                p.MemberId = input.TargetId;
                RemoveRejections(state, p, r => r.Target == TakeoverTarget.Member && r.TargetId == input.TargetId);
                // An existing member has self-service; the link would show data that may belong to the member record.
                await TakeoverCleanup.RevokeAsync(db, state.InvitationsOf(p), clock.GetUtcNow(), ct);
                break;
            case TakeoverTarget.Application:
                if (!state.Applications.ContainsKey(input.TargetId)) throw new DomainException("Offener Antrag nicht gefunden.");
                if (p.ApplicationId is not null) throw new DomainException("Die Person ist schon mit einem Antrag verknüpft.");
                p.ApplicationId = input.TargetId;
                RemoveRejections(state, p, r => r.Target == TakeoverTarget.Application && r.TargetId == input.TargetId);
                await TakeoverCleanup.RevokeAsync(db, state.InvitationsOf(p), clock.GetUtcNow(), ct);
                break;
            default:
                throw new DomainException("Unbekannte Auswahl.");
        }
    }, ct);

    private async Task MergeAsync(TakeoverState state, TakeoverPerson root, TakeoverPerson other, CancellationToken ct)
    {
        var rows = state.RowsOf(other).Select(r => r.Id).ToHashSet();
        RemoveRejections(state, root, r => r.Target == TakeoverTarget.Row && rows.Contains(r.TargetId));
        var own = state.RowsOf(root).Select(r => r.Id).ToHashSet();
        RemoveRejections(state, other, r => r.Target == TakeoverTarget.Row && own.Contains(r.TargetId));
        // An open link would now show the data of the merged records.
        await TakeoverCleanup.RevokeAsync(db, state.InvitationsOf(root).Concat(state.InvitationsOf(other)), clock.GetUtcNow(), ct);
        other.MergedIntoId = root.Id;
        other.MergedAt = clock.GetUtcNow();
        root.MemberId ??= other.MemberId;
        root.ApplicationId ??= other.ApplicationId;
        if (root.Status != other.Status)
        {
            root.Status = TakeoverStatus.Open;
            root.DecidedAt = null;
            root.DecidedBy = null;
        }
        // A household link between the two is meaningless now.
        if (root.HouseholdPersonId is { } head && state.Persons.TryGetValue(head, out var h) && state.Root(h) == root) root.HouseholdPersonId = null;
        state.GroupsChanged();
    }

    /// <summary>Undoes a merge: the person is separate again, with everything that had been merged into it before.</summary>
    public Task SplitAsync(Guid personId, Guid mergedPersonId, CancellationToken ct = default) => ChangeAsync(personId, async (state, p) =>
    {
        var merged = state.Group(p).Skip(1).FirstOrDefault(x => x.Id == mergedPersonId) ?? throw new DomainException("Diese Person ist hier nicht zusammengeführt.");
        await TakeoverCleanup.RevokeAsync(db, state.InvitationsOf(p), clock.GetUtcNow(), ct);
        // A link that came with the merge leaves with it.
        if (merged.MemberId is not null && merged.MemberId == p.MemberId) p.MemberId = null;
        if (merged.ApplicationId is not null && merged.ApplicationId == p.ApplicationId) p.ApplicationId = null;
        var mergedAt = merged.MergedAt;
        merged.MergedIntoId = null;
        merged.MergedAt = null;
        state.GroupsChanged();
        // A value of the other person that was chosen in the meantime leaves as well.
        var choices = TakeoverState.Choices(p);
        foreach (var (field, choice) in choices.Where(c => c.Value.Value != "" && c.Value.At >= mergedAt).ToList())
        {
            var key = TakeoverValues.Key(field, choice.Value);
            var theirs = state.Field(merged, field);
            if (state.Field(p, field).Values.All(v => v.Key != key)
                && (theirs.Values.Any(v => v.Key == key) || (theirs.Choice is { } c && TakeoverValues.Key(field, c.Value) == key)))
                choices.Remove(field);
        }
        TakeoverState.SetChoices(p, choices);
    }, ct);

    /// <summary>Removes the link to a member or an application.</summary>
    public Task UnlinkAsync(Guid personId, CancellationToken ct = default) => ChangeAsync(personId, (state, p) =>
    {
        foreach (var x in state.Group(p)) (x.MemberId, x.ApplicationId) = (null, null);
        return Task.CompletedTask;
    }, ct);

    /// <summary>Not the same person. Stored for every row, so that the pair stays rejected after repeated imports and further merges.</summary>
    public Task RejectPairAsync(PairInput input, CancellationToken ct = default) => ChangeAsync(input.PersonId, (state, p) =>
    {
        List<Guid> targets;
        if (input.Target == TakeoverTarget.Row)
        {
            var other = state.RequireRoot(input.TargetId);
            if (other == p) throw new DomainException("Das ist dieselbe Person.");
            targets = state.RowsOf(other).Select(r => r.Id).ToList();
        }
        else
        {
            if (input.Target == TakeoverTarget.Member ? !state.Members.ContainsKey(input.TargetId) : !state.Applications.ContainsKey(input.TargetId))
                throw new DomainException("Eintrag nicht gefunden.");
            targets = [input.TargetId];
        }
        foreach (var row in state.RowsOf(p))
            foreach (var target in targets)
                if (!state.Rejections.Any(r => r.RowId == row.Id && r.Target == input.Target && r.TargetId == target))
                    db.TakeoverRejections.Add(new() { RowId = row.Id, Target = input.Target, TargetId = target, At = clock.GetUtcNow(), By = actor.Name });
        return Task.CompletedTask;
    }, ct);

    /// <summary>The rejected pair may be suggested again.</summary>
    public Task ReopenPairAsync(PairInput input, CancellationToken ct = default) => ChangeAsync(input.PersonId, (state, p) =>
    {
        if (input.Target != TakeoverTarget.Row)
        {
            RemoveRejections(state, p, r => r.Target == input.Target && r.TargetId == input.TargetId);
            return Task.CompletedTask;
        }
        var other = state.RequireRoot(input.TargetId);
        var (left, right) = (state.RowsOf(p).Select(r => r.Id).ToHashSet(), state.RowsOf(other).Select(r => r.Id).ToHashSet());
        RemoveRejections(state, p, r => r.Target == TakeoverTarget.Row && right.Contains(r.TargetId));
        RemoveRejections(state, other, r => r.Target == TakeoverTarget.Row && left.Contains(r.TargetId));
        return Task.CompletedTask;
    }, ct);

    private void RemoveRejections(TakeoverState state, TakeoverPerson root, Func<TakeoverRejection, bool> which)
    {
        var rows = state.RowsOf(root).Select(r => r.Id).ToHashSet();
        db.TakeoverRejections.RemoveRange(state.Rejections.Where(r => rows.Contains(r.RowId) && which(r)));
    }

    /// <summary>The Präsidium has looked at what the person entered.</summary>
    /// <param name="accept">Also choose every value the person entered.</param>
    public Task ReviewAsync(Guid personId, bool accept, CancellationToken ct = default) => ChangeAsync(personId, (state, p) =>
    {
        var open = state.InvitationsOf(p).Where(i => i is { CompletedAt: not null, ReviewedAt: null }).ToList();
        if (open.Count == 0) throw new DomainException("Es gibt keine neuen Angaben dieser Person.");
        foreach (var i in open)
        {
            i.ReviewedAt = clock.GetUtcNow();
            i.ReviewedBy = actor.Name;
        }
        if (!accept) return Task.CompletedTask;
        var latest = state.RowsOf(p).Where(r => state.Sources[r.SourceId].Kind == TakeoverSourceKind.Completion).MaxBy(r => r.ImportedAt);
        if (latest is not null)
            foreach (var field in TakeoverValues.Decided)
                if (TakeoverValues.Get(state.Data(latest), field) is { } value) Choose(state, p, field, value);
        return Task.CompletedTask;
    }, ct);

    public static FeeCategoryOption DefaultCategory(ClubOptions club) =>
        club.FeeCategories.FirstOrDefault(c => c.Key == "single") ?? club.FeeCategories.FirstOrDefault(c => c.MaxAge is null && !c.RequiresProof) ?? club.FeeCategories[0];
}
