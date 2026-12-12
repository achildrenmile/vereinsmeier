using System.Collections.Concurrent;
using System.Globalization;
using System.Numerics;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Vereinsmeier.Api.Members;

namespace Vereinsmeier.Api.Applications;

public sealed record ChallengeDto(string Challenge, int Difficulty);

/// <summary>A solved challenge that was not used yet.</summary>
public sealed record ChallengeTicket(Guid Id, DateTimeOffset ExpiresAt);

/// <summary>
/// Proof-of-work challenge of the public form (ADR 0008). The server keeps no state for issued challenges;
/// only used ones are remembered until they expire. That is per process, so it needs a single API replica.
/// </summary>
public sealed class ApplicationChallenge(IDataProtectionProvider protection, TimeProvider clock, IConfiguration config)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(30);
    private const string Failed = "Die Sicherheitsprüfung ist fehlgeschlagen oder abgelaufen. Bitte versuch es noch einmal.";

    private readonly IDataProtector protector = protection.CreateProtector("Vereinsmeier.Applications.Challenge.v1");
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> used = new();

    public ChallengeDto Issue()
    {
        var difficulty = Math.Clamp(config.GetValue("Application:ChallengeDifficulty", 16), 0, 32);
        var expires = (clock.GetUtcNow() + Lifetime).ToUnixTimeSeconds();
        return new(protector.Protect(string.Create(CultureInfo.InvariantCulture, $"{Guid.NewGuid():N}|{expires}|{difficulty}")), difficulty);
    }

    /// <summary>Checks signature, expiry, work and reuse, without using the challenge up.</summary>
    public ChallengeTicket Verify(string? challenge, long? nonce)
    {
        if (string.IsNullOrEmpty(challenge) || challenge.Length > 1000 || nonce is null) throw new DomainException(Failed);
        string[] parts;
        try
        {
            parts = protector.Unprotect(challenge).Split('|');
        }
        catch (CryptographicException)
        {
            throw new DomainException(Failed);
        }
        var ticket = new ChallengeTicket(Guid.ParseExact(parts[0], "N"), DateTimeOffset.FromUnixTimeSeconds(long.Parse(parts[1], CultureInfo.InvariantCulture)));
        var difficulty = int.Parse(parts[2], CultureInfo.InvariantCulture);
        if (ticket.ExpiresAt <= clock.GetUtcNow() || LeadingZeroBits(challenge, nonce.Value) < difficulty || used.ContainsKey(ticket.Id))
            throw new DomainException(Failed);
        return ticket;
    }

    /// <summary>Uses the challenge up. Called after the form is valid, so a typo does not cost a new challenge.</summary>
    public void Consume(ChallengeTicket ticket)
    {
        var now = clock.GetUtcNow();
        foreach (var (id, expires) in used)
            if (expires <= now) used.TryRemove(id, out _);
        if (!used.TryAdd(ticket.Id, ticket.ExpiresAt)) throw new DomainException(Failed);
    }

    public static int LeadingZeroBits(string challenge, long nonce)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{challenge}:{nonce}")));
        return BitOperations.LeadingZeroCount(BinaryPrimitives.ReadUInt64BigEndian(hash));
    }
}
