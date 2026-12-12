using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Members;

namespace Vereinsmeier.Api.Applications;

/// <summary>Section "Identity": admin API of the identity provider. The secret comes from the environment, never from a file.</summary>
public sealed class LoginAccountOptions
{
    public string BaseUrl { get; set; } = "";
    public string Realm { get; set; } = "";
    public string ClientId { get; set; } = "";
    public string ClientSecret { get; set; } = "";
    /// <summary>
    /// Client of the web app. If set, the page after the password setup links back to the app (<c>PublicUrl</c>),
    /// which must be a valid redirect URI of that client; otherwise Keycloak refuses the invitation.
    /// </summary>
    public string AppClientId { get; set; } = "";

    public bool Configured => new[] { BaseUrl, Realm, ClientId, ClientSecret }.All(v => !string.IsNullOrWhiteSpace(v));
}

/// <param name="EmailVerified">The address was confirmed by double opt-in.</param>
public sealed record LoginPerson(Guid MemberId, string Email, string FirstName, string LastName, bool EmailVerified);

/// <summary>The address belongs to an account this app did not create for the member. Such an account is never linked or changed.</summary>
public sealed class LoginAddressTakenException() : Exception("The address already has a login account.");

/// <summary>A failed call; the message holds the step and the status only, no address, token or response body.</summary>
public sealed class LoginServiceException(string message, bool unreachable = false) : Exception(message)
{
    /// <summary>The service as a whole does not work (network, client login), so further calls are pointless now.</summary>
    public bool Unreachable { get; } = unreachable;
}

public interface ILoginAccounts
{
    bool Available { get; }

    /// <summary>
    /// Creates the account with the role "mitglied" and returns its subject. Repeating the call after a failure
    /// continues with the account created before. Throws <see cref="LoginAddressTakenException"/> for a foreign account.
    /// </summary>
    Task<string> EnsureAsync(LoginPerson person, CancellationToken ct = default);

    /// <summary>Lets the identity provider send the mail for setting the password.</summary>
    Task SendInvitationAsync(string subject, bool emailVerified, CancellationToken ct = default);

    /// <summary>
    /// Realm roles of an account, by subject or else by address; reads only. Empty: no account with this address.
    /// Null: the roles are not known.
    /// </summary>
    Task<IReadOnlyCollection<string>?> RolesAsync(string? subject, string email, CancellationToken ct = default) => Task.FromResult<IReadOnlyCollection<string>?>(null);
}

/// <summary>Keycloak admin REST API with a confidential service client (client credentials).</summary>
public sealed class KeycloakAccounts(HttpClient http, IOptions<LoginAccountOptions> options, TimeProvider clock, IConfiguration config) : ILoginAccounts
{
    /// <summary>User attribute that marks an account as created here for this member; only admins can write it.</summary>
    public const string MemberAttribute = "vereinsmeierMemberId";
    public const string Role = Platform.Roles.Mitglied;
    private static readonly TimeSpan InvitationLifespan = TimeSpan.FromDays(7);

    private string? token;
    private DateTimeOffset tokenValidUntil;

    private LoginAccountOptions O => options.Value;
    private string Server => O.BaseUrl.TrimEnd('/');
    private string Realm => Uri.EscapeDataString(O.Realm);

    public bool Available => O.Configured;

    public async Task<string> EnsureAsync(LoginPerson person, CancellationToken ct = default)
    {
        var id = await FindOwnAsync("email", person, ct) ?? await CreateAsync(person, ct);
        await AssignRoleAsync(id, ct);
        return id;
    }

    public async Task SendInvitationAsync(string subject, bool emailVerified, CancellationToken ct = default)
    {
        string[] actions = emailVerified ? ["UPDATE_PASSWORD"] : ["VERIFY_EMAIL", "UPDATE_PASSWORD"];
        var back = string.IsNullOrWhiteSpace(O.AppClientId) || string.IsNullOrWhiteSpace(config["PublicUrl"]) ? ""
            : $"&client_id={Uri.EscapeDataString(O.AppClientId)}&redirect_uri={Uri.EscapeDataString(config["PublicUrl"]!.TrimEnd('/') + "/")}";
        using var _ = await CallAsync("send invitation", HttpMethod.Put,
            $"/users/{Uri.EscapeDataString(subject)}/execute-actions-email?lifespan={(int)InvitationLifespan.TotalSeconds}{back}", actions, ct);
    }

    public async Task<IReadOnlyCollection<string>?> RolesAsync(string? subject, string email, CancellationToken ct = default)
    {
        if (subject is null)
        {
            if (string.IsNullOrWhiteSpace(email)) return null;
            using var found = await CallAsync("find account", HttpMethod.Get, $"/users?email={Uri.EscapeDataString(email)}&exact=true&briefRepresentation=true", null, ct);
            using var doc = JsonDocument.Parse(await found.Content.ReadAsStringAsync(ct));
            var users = doc.RootElement.EnumerateArray().ToList();
            if (users.Count == 0) return [];
            if (users.Count > 1) return null;
            subject = users[0].GetProperty("id").GetString()!;
        }
        // "composite" also contains roles that come through another role or a group.
        using var res = await CallAsync("read roles", HttpMethod.Get, $"/users/{Uri.EscapeDataString(subject)}/role-mappings/realm/composite", null, ct);
        return (await res.Content.ReadFromJsonAsync<List<RoleRef>>(ct))?.Select(r => r.Name).ToList();
    }

    /// <summary>The id of the account created earlier for this member; null if the address is free.</summary>
    private async Task<string?> FindOwnAsync(string field, LoginPerson person, CancellationToken ct)
    {
        using var res = await CallAsync("find account", HttpMethod.Get, $"/users?{field}={Uri.EscapeDataString(person.Email)}&exact=true&briefRepresentation=false", null, ct);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
        var users = doc.RootElement.EnumerateArray().ToList();
        if (users.Count == 0) return null;
        var own = users.Count == 1 && users[0].TryGetProperty("attributes", out var attributes) && attributes.ValueKind == JsonValueKind.Object
            && attributes.TryGetProperty(MemberAttribute, out var marker)
            && marker.EnumerateArray().Any(v => v.GetString() == person.MemberId.ToString());
        return own ? users[0].GetProperty("id").GetString() : throw new LoginAddressTakenException();
    }

    private async Task<string> CreateAsync(LoginPerson person, CancellationToken ct)
    {
        using var res = await CallAsync("create account", HttpMethod.Post, "/users", new
        {
            username = person.Email, email = person.Email, firstName = person.FirstName, lastName = person.LastName,
            enabled = true, emailVerified = person.EmailVerified,
            attributes = new Dictionary<string, string[]> { [MemberAttribute] = [person.MemberId.ToString()] },
        }, ct, HttpStatusCode.Conflict);
        if (res.StatusCode != HttpStatusCode.Conflict && res.Headers.Location?.ToString().TrimEnd('/').Split('/')[^1] is { Length: > 0 } id) return id;
        // The address is used as a username, or another process was faster.
        return await FindOwnAsync("username", person, ct) ?? throw new LoginAddressTakenException();
    }

    /// <summary>The per-user lists need only the permission "manage-users", not the right to read the whole realm.</summary>
    private async Task AssignRoleAsync(string id, CancellationToken ct)
    {
        var path = $"/users/{Uri.EscapeDataString(id)}/role-mappings/realm";
        if (await FindRoleAsync(path + "/available", ct) is { } role)
        {
            using var _ = await CallAsync("assign role", HttpMethod.Post, path, new[] { role }, ct);
            return;
        }
        if (await FindRoleAsync(path, ct) is null) throw new LoginServiceException($"assign role: realm role '{Role}' not found");
    }

    private sealed record RoleRef(string Id, string Name);

    private async Task<RoleRef?> FindRoleAsync(string path, CancellationToken ct)
    {
        using var res = await CallAsync("read roles", HttpMethod.Get, path, null, ct);
        return (await res.Content.ReadFromJsonAsync<List<RoleRef>>(ct))?.FirstOrDefault(r => r.Name == Role);
    }

    private async Task<HttpResponseMessage> CallAsync(string step, HttpMethod method, string path, object? body, CancellationToken ct, HttpStatusCode? accepted = null)
    {
        var request = new HttpRequestMessage(method, $"{Server}/admin/realms/{Realm}{path}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await TokenAsync(ct));
        if (body is not null) request.Content = JsonContent.Create(body);
        return await SendAsync(step, request, accepted, ct);
    }

    private async Task<string> TokenAsync(CancellationToken ct)
    {
        if (token is not null && clock.GetUtcNow() < tokenValidUntil) return token;
        using var res = await SendAsync("client login", new HttpRequestMessage(HttpMethod.Post, $"{Server}/realms/{Realm}/protocol/openid-connect/token")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials", ["client_id"] = O.ClientId, ["client_secret"] = O.ClientSecret,
            }),
        }, null, ct, unreachable: true);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
        token = doc.RootElement.GetProperty("access_token").GetString()!;
        tokenValidUntil = clock.GetUtcNow().AddSeconds(doc.RootElement.GetProperty("expires_in").GetInt32() - 20);
        return token;
    }

    private async Task<HttpResponseMessage> SendAsync(string step, HttpRequestMessage request, HttpStatusCode? accepted, CancellationToken ct, bool unreachable = false)
    {
        HttpResponseMessage res;
        using (request)
        {
            try
            {
                res = await http.SendAsync(request, ct);
            }
            catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
            {
                throw new LoginServiceException($"{step}: {(ex is HttpRequestException h ? h.HttpRequestError.ToString() : "timeout")}", unreachable: true);
            }
        }
        if (res.IsSuccessStatusCode || res.StatusCode == accepted) return res;
        var status = (int)res.StatusCode;
        res.Dispose();
        throw new LoginServiceException($"{step}: HTTP {status}", unreachable);
    }
}
