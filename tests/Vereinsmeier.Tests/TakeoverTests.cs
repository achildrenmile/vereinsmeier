using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Takeover;

namespace Vereinsmeier.Tests;

/// <summary>UC-T-01 to UC-T-04 through the HTTP API. All persons are invented.</summary>
[Trait("Category", "Integration")]
public class TakeoverTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private static readonly DateTimeOffset Start = new(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);

    private sealed class App : IAsyncDisposable
    {
        public FixedClock Clock { get; } = new(Start);
        public WebApplicationFactory<Program> Factory { get; }
        public HttpClient Http { get; }
        public SqlWriteLog Writes { get; } = new();

        public App(PostgresFixture pg, params (string Key, string Value)[] settings)
        {
            var connection = pg.NewDatabase("t");
            Factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            {
                b.UseSetting("ConnectionStrings:Db", connection);
                b.UseSetting("VM_ROLE", "api");
                b.UseSetting("Db:MigrateOnStart", "false");
                b.UseSetting("PublicUrl", "https://app.example.org");
                b.UseSetting("Club:Iban", "AT611904300234573201");
                foreach (var (key, value) in settings) b.UseSetting(key, value);
                b.ConfigureTestServices(s =>
                {
                    s.AddSingleton<TimeProvider>(Clock);
                    s.ConfigureDbContext<VereinsDb>(o => o.AddInterceptors(Writes));
                    s.AddAuthentication(o => { o.DefaultAuthenticateScheme = "test"; o.DefaultChallengeScheme = "test"; })
                        .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>("test", _ => { });
                });
            });
            Http = Factory.CreateClient();
        }

        public async Task<T> ScopeAsync<T>(Func<IServiceProvider, Task<T>> use)
        {
            await using var scope = Factory.Services.CreateAsyncScope();
            return await use(scope.ServiceProvider);
        }

        public Task<T> DbAsync<T>(Func<VereinsDb, Task<T>> use) => ScopeAsync(s => use(s.GetRequiredService<VereinsDb>()));

        public Task<HttpResponseMessage> RawAsync(HttpMethod method, string url, object? body = null, string? roles = "praesident")
        {
            var r = new HttpRequestMessage(method, "/api" + url);
            if (roles is not null)
            {
                r.Headers.Add("X-Test-Roles", roles);
                r.Headers.Add("X-Test-Amr", "pwd,otp");
            }
            if (body is not null) r.Content = body as HttpContent ?? JsonContent.Create(body);
            return Http.SendAsync(r);
        }

        public async Task<JsonElement> CallAsync(HttpMethod method, string url, object? body = null, string? roles = "praesident")
        {
            var r = await RawAsync(method, url, body, roles);
            var text = await r.Content.ReadAsStringAsync();
            Assert.True(r.IsSuccessStatusCode, $"{method} {url}: {r.StatusCode} {text}");
            return text == "" ? default : JsonDocument.Parse(text).RootElement;
        }

        public Task<JsonElement> GetAsync(string url) => CallAsync(HttpMethod.Get, url);
        public Task<JsonElement> PostAsync(string url, object? body = null) => CallAsync(HttpMethod.Post, url, body);
        public Task<JsonElement> PutAsync(string url, object? body = null) => CallAsync(HttpMethod.Put, url, body);

        public async Task FailsAsync(HttpMethod method, string url, object? body, string part, string? roles = "praesident")
        {
            var r = await RawAsync(method, url, body, roles);
            var text = await r.Content.ReadAsStringAsync();
            Assert.True(r.StatusCode == HttpStatusCode.UnprocessableEntity, $"{url}: {r.StatusCode} {text}");
            Assert.Contains(part, JsonDocument.Parse(text).RootElement.GetProperty("error").GetString());
        }

        public async Task<string> SourceAsync(TakeoverSourceKind kind, string name) =>
            (await PostAsync("/takeover/sources", new { kind = kind.ToString(), name })).GetProperty("id").GetString()!;

        public static MultipartFormDataContent File(string csv, object? layout = null)
        {
            var form = new MultipartFormDataContent { { new ByteArrayContent(Encoding.UTF8.GetBytes(csv)), "file", "liste.csv" } };
            if (layout is not null) form.Add(new StringContent(JsonSerializer.Serialize(layout)), "layout");
            return form;
        }

        public Task<JsonElement> ImportAsync(string source, string csv, object? layout = null) => PostAsync($"/takeover/sources/{source}/import", File(csv, layout));

        /// <summary>Creates a member list and returns its id.</summary>
        public async Task<string> ListAsync(string csv, string name = "Liste")
        {
            var id = await SourceAsync(TakeoverSourceKind.MemberList, name);
            await ImportAsync(id, csv);
            return id;
        }

        public async Task<List<JsonElement>> PersonsAsync() => (await GetAsync("/takeover/persons")).EnumerateArray().ToList();

        public async Task<string> IdAsync(string name, string? source = null) =>
            (await PersonsAsync()).Single(p => p.GetProperty("name").GetString() == name
                && (source is null || p.GetProperty("sources").EnumerateArray().Any(s => s.GetString() == source))).GetProperty("id").GetString()!;

        public async Task<JsonElement> FieldAsync(string person, TakeoverField field) =>
            (await GetAsync($"/takeover/persons/{person}")).GetProperty("fields").EnumerateArray().Single(f => f.GetProperty("field").GetString() == field.ToString());

        public Task ChooseAsync(string person, TakeoverField field, string? value) => PutAsync($"/takeover/persons/{person}/choices/{field}", new { value });
        public Task DecideAsync(string person, TakeoverStatus status, string? note = null) => PutAsync($"/takeover/persons/{person}/decision", new { status = status.ToString(), note });

        public async Task<JsonElement> TakeOverAsync(object? resolutionId = null, params string[] ids)
        {
            var body = new { personIds = ids.Length == 0 ? null : ids, resolutionId };
            var preview = await PostAsync("/takeover/preview", body);
            Assert.All(preview.GetProperty("items").EnumerateArray(), i => Assert.Empty(i.GetProperty("problems").EnumerateArray().Select(p => p.GetString())));
            return await PostAsync("/takeover/execute", new { body.personIds, resolutionId, stamp = preview.GetProperty("stamp").GetString() });
        }

        public Task<List<OutboxMail>> MailsAsync() => DbAsync(db => db.OutboxMails.AsNoTracking().OrderBy(m => m.CreatedAt).ToListAsync());

        public async Task<string> TokenAsync(string to)
        {
            var body = (await MailsAsync()).Last(m => m.To == to && m.Body.Contains("#token=")).Body;
            return Regex.Match(body, @"https://app\.example\.org/meine-angaben#token=([A-Za-z0-9_-]{43})\s").Groups[1].Value;
        }

        public Task<int> RunJobAsync() => ScopeAsync(s => s.GetServices<IDailyMemberJob>().OfType<TakeoverDeletionJob>().Single().RunAsync());

        public Task<int> StagedAsync() => DbAsync(async db => await db.TakeoverSources.CountAsync() + await db.TakeoverRows.CountAsync() + await db.TakeoverPersons.CountAsync()
            + await db.TakeoverRejections.CountAsync() + await db.TakeoverInvitations.CountAsync());

        public async Task<Member> MemberAsync(string first, string last, string email, Action<Member>? more = null)
        {
            var m = new Member { FirstName = first, LastName = last, Email = email, Status = MemberStatus.Active, AppliedOn = new(2026, 1, 1), EntryDate = new(2026, 1, 1) };
            more?.Invoke(m);
            await DbAsync(async db =>
            {
                m.Number ??= (await db.Members.MaxAsync(x => x.Number) ?? 0) + 1;
                db.Members.Add(m);
                return await db.SaveChangesAsync();
            });
            return m;
        }

        public async ValueTask DisposeAsync() => await Factory.DisposeAsync();
    }

    private const string Header = "Nr;Vorname;Nachname;E-Mail;Telefon;Rufzeichen;Geburtsdatum;Straße;PLZ;Ort;Eintritt\n";
    private const string Anna = "1;Anna;Muster;anna@example.org;0660 1234567;OE8XYZ;1.2.1985;Testweg 1;9500;Villach;1.3.2020\n";

    // UC-T-01

    [Fact]
    public async Task Only_the_praesidium_may_use_the_takeover()
    {
        await using var app = new App(pg);
        foreach (var (method, url) in new[] { (HttpMethod.Get, "/takeover"), (HttpMethod.Get, "/takeover/persons"), (HttpMethod.Get, "/takeover/duplicates"), (HttpMethod.Get, "/takeover/members"),
            (HttpMethod.Delete, "/takeover"), (HttpMethod.Post, "/takeover/execute"), (HttpMethod.Get, $"/takeover/persons/{Guid.NewGuid()}") })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await app.RawAsync(method, url, null, null)).StatusCode);
            foreach (var role in new[] { "mitglied", "kassier", "rechnungspruefer" })
                Assert.Equal(HttpStatusCode.Forbidden, (await app.RawAsync(method, url, null, role)).StatusCode);
        }
    }

    [Fact]
    public async Task Website_accounts_are_previewed_mapped_and_never_store_passwords()
    {
        await using var app = new App(pg);
        var id = await app.SourceAsync(TakeoverSourceKind.WebsiteAccounts, "Webseite");
        const string csv = "user_login,user_email,first_name,last_name,display_name,role,user_registered,user_pass,wert,bemerkung\n"
            + "anna.m,anna@example.org,Anna,Muster,Anna M.,subscriber,2021-04-05 10:11:12,geheim1,$P$Babcdefghijklmnop1234567890ab,vertraulich\n";
        var preview = await app.PostAsync($"/takeover/sources/{id}/preview", App.File(csv));
        Assert.DoesNotContain("geheim1", preview.GetRawText());
        Assert.DoesNotContain("$P$B", preview.GetRawText());
        Assert.Equal(["user_pass", "wert"], preview.GetProperty("hiddenColumns").EnumerateArray().Select(c => c.GetString()));
        Assert.Equal(0, await app.DbAsync(db => db.TakeoverRows.CountAsync()));
        await app.FailsAsync(HttpMethod.Post, $"/takeover/sources/{id}/import", App.File(csv, new { columns = new Dictionary<string, string> { ["user_pass"] = "DisplayName" } }), "Passwörtern");
        await app.FailsAsync(HttpMethod.Post, $"/takeover/sources/{id}/import", App.File(csv, new { columns = new Dictionary<string, string> { ["user_login"] = "Username" }, keyColumn = "wert" }), "Passwörtern");

        await app.ImportAsync(id, csv, new { columns = new Dictionary<string, string> { ["user_login"] = "Username", ["display_name"] = "DisplayName" } });
        var row = await app.DbAsync(db => db.TakeoverRows.AsNoTracking().SingleAsync());
        Assert.Equal(new() { [TakeoverField.DisplayName] = "Anna M.", [TakeoverField.Username] = "anna.m" }, TakeoverValues.Read(row.Data));
        // The mapping is remembered for the next file.
        var again = await app.PostAsync($"/takeover/sources/{id}/preview", App.File(csv));
        Assert.Equal(2, again.GetProperty("layout").GetProperty("columns").EnumerateObject().Count());
        Assert.Equal(1, again.GetProperty("counts").GetProperty("unchanged").GetInt32());
    }

    [Fact]
    public async Task Reimport_updates_by_key_marks_missing_rows_and_keeps_choices()
    {
        await using var app = new App(pg);
        var id = await app.SourceAsync(TakeoverSourceKind.MemberList, "Liste");
        var layout = new { columns = new Dictionary<string, string> { ["Nr"] = "Role", ["Vorname"] = "FirstName", ["Nachname"] = "LastName", ["E-Mail"] = "Email" }, keyColumn = "Nr" };
        await app.ImportAsync(id, "Nr;Vorname;Nachname;E-Mail\n1;Anna;Muster;anna@example.org\n2;Bert;Berger;bert@example.org\n", layout);
        var anna = await app.IdAsync("Anna Muster");
        await app.ChooseAsync(anna, TakeoverField.Email, "richtig@example.org");

        // Name changed, Bert missing, Clara new.
        var result = await app.ImportAsync(id, "Nr;Vorname;Nachname;E-Mail\n1;Anna;Neumann;neu@example.org\n3;Clara;Huber;clara@example.org\n");
        var counts = result.GetProperty("counts");
        Assert.Equal((1, 1, 1), (counts.GetProperty("new").GetInt32(), counts.GetProperty("updated").GetInt32(), counts.GetProperty("missing").GetInt32()));
        Assert.Equal(3, (await app.PersonsAsync()).Count);
        Assert.Equal(anna, await app.IdAsync("Anna Neumann"));
        Assert.True((await app.PersonsAsync()).Single(p => p.GetProperty("name").GetString() == "Bert Berger").GetProperty("goneFromSource").GetBoolean());

        var email = await app.FieldAsync(anna, TakeoverField.Email);
        Assert.Equal(("Contradiction", "richtig@example.org"), (email.GetProperty("status").GetString(), email.GetProperty("value").GetString()));
        Assert.True(email.GetProperty("values").EnumerateArray().Single().GetProperty("isNew").GetBoolean());
        // Confirming the earlier choice settles it, also for the next import.
        await app.ChooseAsync(anna, TakeoverField.Email, "richtig@example.org");
        await app.ImportAsync(id, "Nr;Vorname;Nachname;E-Mail\n1;Anna;Neumann;neu@example.org\n2;Bert;Berger;bert@example.org\n");
        Assert.Equal("Chosen", (await app.FieldAsync(anna, TakeoverField.Email)).GetProperty("status").GetString());
        Assert.Null(await app.DbAsync(db => db.TakeoverRows.Where(r => r.Data.Contains("Bert")).Select(r => r.MissingSince).SingleAsync()));
    }

    [Fact]
    public async Task Bank_source_reuses_imported_credits()
    {
        await using var app = new App(pg);
        await app.DbAsync(db =>
        {
            db.BankTransactions.AddRange(
                new BankTransaction { ExternalId = "1", BookingDate = new(2026, 1, 5), Amount = 30, CounterpartyName = "Anna Muster", CounterpartyIban = "AT021100000012345678" },
                new BankTransaction { ExternalId = "2", BookingDate = new(2026, 2, 5), Amount = 30, CounterpartyName = "Muster Anna", CounterpartyIban = "AT021100000012345678" },
                new BankTransaction { ExternalId = "3", BookingDate = new(2026, 2, 5), Amount = 99, CounterpartyName = "Firma Test" },
                new BankTransaction { ExternalId = "4", BookingDate = new(2026, 2, 5), Amount = -30, CounterpartyName = "Ausgabe Test" });
            return db.SaveChangesAsync();
        });
        var id = await app.SourceAsync(TakeoverSourceKind.BankStatement, "Konto");
        var preview = await app.PostAsync($"/takeover/sources/{id}/bank-preview", new { amounts = new[] { 30 } });
        Assert.Equal(1, preview.GetProperty("counts").GetProperty("rows").GetInt32());
        await app.PostAsync($"/takeover/sources/{id}/bank-import", new { });
        var persons = await app.PersonsAsync();
        Assert.Equal(["Firma Test", "Muster Anna"], persons.Select(p => p.GetProperty("name").GetString()));
        Assert.Contains("05.02.2026", persons[1].GetProperty("lastPayment").GetString());
        Assert.DoesNotContain("AT02", string.Concat(await app.DbAsync(db => db.TakeoverRows.Select(r => r.Data).ToListAsync())));
        var other = await app.SourceAsync(TakeoverSourceKind.MemberList, "Liste");
        await app.FailsAsync(HttpMethod.Post, $"/takeover/sources/{other}/bank-import", new { }, "Kontoauszug");
    }

    [Fact]
    public async Task Chat_list_without_a_heading_loses_nobody()
    {
        await using var app = new App(pg);
        var chat = await app.SourceAsync(TakeoverSourceKind.ChatGroup, "Chat");
        var rows = (await app.PostAsync($"/takeover/sources/{chat}/preview", App.File("Anna Muster\nBert Berger\n"))).GetProperty("counts").GetProperty("rows").GetInt32();
        Assert.Equal(2, rows);
        await app.ImportAsync(chat, "Anna Muster\nBert Berger\n");
        await app.ImportAsync(chat, "Clara Huber\nAnna Muster\nBert Berger\n");
        Assert.Equal(["Anna Muster", "Bert Berger", "Clara Huber"], (await app.PersonsAsync()).Select(p => p.GetProperty("name").GetString()));
        // A known heading is still one.
        var other = await app.SourceAsync(TakeoverSourceKind.ChatGroup, "Chat 2");
        Assert.Equal(1, (await app.PostAsync($"/takeover/sources/{other}/preview", App.File("Name\nDora Antrag\n"))).GetProperty("counts").GetProperty("rows").GetInt32());
    }

    // UC-T-02

    [Fact]
    public async Task Duplicates_across_sources_members_and_applications()
    {
        await using var app = new App(pg);
        var member = await app.MemberAsync("Anna", "Muster", "andere@example.org", m => m.CallSign = "OE8XYZ");
        await app.DbAsync(db =>
        {
            db.MembershipApplications.Add(new() { Status = ApplicationStatus.Applied, FirstName = "Dora", LastName = "Antrag", Email = "dora@example.org", Phone = "+43 664 1112223", BirthDate = new(1990, 1, 1), FeeCategory = "single", SubmittedAt = Start });
            return db.SaveChangesAsync();
        });
        await app.ListAsync(Header + Anna
            + "2;Bert;Muster;anna@example.org;;;;;;;\n"        // family: same address, other first name
            + "3;Dora;Antrag;;0664 111 22 23;;;;;;\n");
        var web = await app.SourceAsync(TakeoverSourceKind.WebsiteAccounts, "Webseite");
        await app.ImportAsync(web, "login,email,display_name\nanna.m,ANNA@example.org,Anna Mustr\n");

        var found = (await app.GetAsync("/takeover/duplicates")).GetProperty("suggestions").EnumerateArray().Select(s =>
        {
            var names = new[] { s.GetProperty("left"), s.GetProperty("right") }.Select(x => $"{x.GetProperty("target").GetString()}:{x.GetProperty("name").GetString()}").Order(StringComparer.Ordinal);
            return $"{s.GetProperty("strength").GetString()} {string.Join(" / ", names)}{(s.GetProperty("family").GetBoolean() ? " Familie" : "")}";
        }).ToHashSet();
        Assert.Contains("Strong Member:Anna Muster / Row:Anna Muster", found);
        Assert.Contains("Strong Application:Dora Antrag / Row:Dora Antrag", found);
        Assert.Contains("Strong Row:Anna Muster / Row:Bert Muster Familie", found);
        Assert.Contains("Strong Row:Anna Muster / Row:Anna Mustr", found);
        Assert.Contains("Weak Member:Anna Muster / Row:Anna Mustr", found);
        // Suggestions alone change nothing.
        Assert.Equal(4, (await app.PersonsAsync()).Count);
        Assert.All(await app.DbAsync(db => db.TakeoverPersons.ToListAsync()), p => Assert.Null(p.MemberId));

        var anna = await app.IdAsync("Anna Muster");
        await app.DecideAsync(anna, TakeoverStatus.Member);
        var preview = await app.PostAsync("/takeover/preview", new { });
        Assert.Contains(preview.GetProperty("items")[0].GetProperty("problems").EnumerateArray(), p => p.GetString()!.Contains("Dublette"));
        Assert.NotEqual(Guid.Empty, member.Id);
    }

    [Fact]
    public async Task Rejected_pair_stays_rejected_after_reimport_and_can_be_reopened()
    {
        await using var app = new App(pg);
        const string csv = Header + "1;Anna;Muster;familie@example.org;;;;;;;\n2;Bert;Muster;familie@example.org;;;;;;;\n";
        var id = await app.ListAsync(csv);
        var (anna, bert) = (await app.IdAsync("Anna Muster"), await app.IdAsync("Bert Muster"));
        var pair = new { personId = anna, target = "Row", targetId = bert };
        await app.PostAsync("/takeover/duplicates/reject", pair);
        await app.ImportAsync(id, csv.Replace("Bert;Muster;familie@example.org;", "Bert;Muster;familie@example.org;0660 999 88 77"));
        var d = await app.GetAsync("/takeover/duplicates");
        Assert.Empty(d.GetProperty("suggestions").EnumerateArray());
        Assert.Single(d.GetProperty("rejected").EnumerateArray());
        await app.PostAsync("/takeover/duplicates/reopen", new { personId = bert, target = "Row", targetId = anna });
        d = await app.GetAsync("/takeover/duplicates");
        Assert.Single(d.GetProperty("suggestions").EnumerateArray());
        Assert.Empty(d.GetProperty("rejected").EnumerateArray());
    }

    [Fact]
    public async Task Merge_shows_contradictions_and_can_be_undone()
    {
        await using var app = new App(pg);
        await app.ListAsync(Header + Anna);
        await app.ListAsync("Vorname;Nachname;E-Mail;Telefon;PLZ;Ort\nAnna;Muster;anna@example.org;0660/999;9500;Villach\n", "Zweite");
        var (a, b) = (await app.IdAsync("Anna Muster", "Liste"), await app.IdAsync("Anna Muster", "Zweite"));
        await app.ChooseAsync(b, TakeoverField.Phone, "0660 5554443");
        await app.PostAsync("/takeover/duplicates/confirm", new { personId = a, target = "Row", targetId = b });

        var person = await app.GetAsync($"/takeover/persons/{a}");
        Assert.Single(await app.PersonsAsync());
        Assert.Equal(b, person.GetProperty("merged")[0].GetProperty("id").GetString());
        // The choice of the merged person counts; a partial address is no contradiction.
        var phone = await app.FieldAsync(a, TakeoverField.Phone);
        Assert.Equal("+436605554443", phone.GetProperty("value").GetString());
        Assert.Equal("Single", (await app.FieldAsync(a, TakeoverField.Address)).GetProperty("status").GetString());
        Assert.Equal("Testweg 1, 9500 Villach", (await app.FieldAsync(a, TakeoverField.Address)).GetProperty("display").GetString());
        await app.FailsAsync(HttpMethod.Put, $"/takeover/persons/{b}/decision", new { status = "Member" }, "zusammengeführt");

        await app.PostAsync($"/takeover/persons/{a}/split", new { personId = b });
        Assert.Equal(2, (await app.PersonsAsync()).Count);
        Assert.Equal("+436601234567", (await app.FieldAsync(a, TakeoverField.Phone)).GetProperty("value").GetString());
    }

    // UC-T-03

    [Fact]
    public async Task Contradiction_is_settled_by_choice_or_own_value_and_invalid_values_are_refused()
    {
        await using var app = new App(pg);
        await app.ListAsync(Header + Anna);
        app.Clock.Now += TimeSpan.FromMinutes(1); // sources are shown in the order of their creation
        await app.ListAsync("Vorname;Nachname;E-Mail;Geburtsdatum\nAnna;Muster;anna@example.org;2.2.1985\n", "Zweite");
        var (a, b) = (await app.IdAsync("Anna Muster", "Liste"), await app.IdAsync("Anna Muster", "Zweite"));
        await app.PostAsync("/takeover/duplicates/confirm", new { personId = a, target = "Row", targetId = b });
        var birth = await app.FieldAsync(a, TakeoverField.BirthDate);
        Assert.Equal("Contradiction", birth.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, birth.GetProperty("value").ValueKind);
        Assert.Equal(["Liste", "Zweite"], birth.GetProperty("values").EnumerateArray().SelectMany(v => v.GetProperty("sources").EnumerateArray()).Select(s => s.GetString()));
        await app.DecideAsync(a, TakeoverStatus.Member, "Vater fragen");
        await app.FailsAsync(HttpMethod.Post, "/takeover/execute", new { stamp = "x" }, "widersprüchliche");

        await app.FailsAsync(HttpMethod.Put, $"/takeover/persons/{a}/choices/BirthDate", new { value = "1.1.2030" }, "Geburtsdatum");
        await app.FailsAsync(HttpMethod.Put, $"/takeover/persons/{a}/choices/Email", new { value = "kaputt" }, "E-Mail");
        await app.FailsAsync(HttpMethod.Put, $"/takeover/persons/{a}/choices/Username", new { value = "x" }, "nicht gewählt");
        await app.ChooseAsync(a, TakeoverField.BirthDate, "1985-02-02");
        birth = await app.FieldAsync(a, TakeoverField.BirthDate);
        Assert.Equal(("Chosen", "02.02.1985", "tester"), (birth.GetProperty("status").GetString(), birth.GetProperty("display").GetString(), birth.GetProperty("chosenBy").GetString()));
        await app.CallAsync(HttpMethod.Delete, $"/takeover/persons/{a}/choices/BirthDate");
        Assert.Equal("Contradiction", (await app.FieldAsync(a, TakeoverField.BirthDate)).GetProperty("status").GetString());
        await app.ChooseAsync(a, TakeoverField.BirthDate, null);
        Assert.True((await app.FieldAsync(a, TakeoverField.BirthDate)).GetProperty("leftEmpty").GetBoolean());
        Assert.Equal("Vater fragen", (await app.GetAsync($"/takeover/persons/{a}")).GetProperty("note").GetString());
    }

    [Fact]
    public async Task Staged_people_appear_nowhere_else()
    {
        await using var app = new App(pg);
        await app.MemberAsync("Paula", "Test", "paula@example.org");
        await app.ListAsync(Header + Anna);
        await app.DecideAsync(await app.IdAsync("Anna Muster"), TakeoverStatus.Member);
        Assert.DoesNotContain("anna", (await app.GetAsync("/members")).GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("anna", (await app.GetAsync("/onboarding")).GetRawText(), StringComparison.OrdinalIgnoreCase);
        var lines = await app.ScopeAsync(s => s.GetRequiredService<FeeService>().PreviewAsync(2027, new(2027, 3, 1)));
        Assert.Single(lines);
        Assert.Equal(1, await app.DbAsync(db => db.Members.CountAsync()));
        Assert.Empty(await app.MailsAsync());
    }

    // UC-T-04: personal link

    private static object Form(string token, object? more = null)
    {
        var d = new Dictionary<string, object?>
        {
            ["token"] = token, ["firstName"] = "Anna", ["lastName"] = "Muster", ["email"] = "anna@example.org", ["phone"] = "0660 1234567", ["birthDate"] = "1985-02-01",
            ["street"] = "Neuer Weg 5", ["postalCode"] = "9020", ["city"] = "Klagenfurt", ["statutesAccepted"] = true, ["privacyAccepted"] = true, ["photoConsent"] = false, ["textVersion"] = "T1/1",
        };
        foreach (var p in more?.GetType().GetProperties() ?? []) d[p.Name] = p.GetValue(more);
        return d;
    }

    private static async Task<string> VersionAsync(App app, string token) =>
        (await app.CallAsync(HttpMethod.Post, "/takeover-completion/open", new { token }, null)).GetProperty("textVersion").GetString()!;

    /// <summary>A mail scanner or a preview may open the link; only sending the form changes something.</summary>
    [Fact]
    public async Task Opening_the_personal_link_writes_nothing()
    {
        await using var app = new App(pg);
        await app.ListAsync(Header + Anna);
        var anna = await app.IdAsync("Anna Muster");
        await app.DecideAsync(anna, TakeoverStatus.Member, "Interne Notiz");
        await app.PostAsync($"/takeover/persons/{anna}/link");
        var token = await app.TokenAsync("anna@example.org");
        Assert.NotEmpty(app.Writes.Take());

        for (var i = 0; i < 2; i++) await app.CallAsync(HttpMethod.Post, "/takeover-completion/open", new { token }, null);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await app.RawAsync(HttpMethod.Post, "/takeover-completion/open", new { token = token[..^3] }, null)).StatusCode);
        var writes = app.Writes.Take();
        Assert.True(writes.Count == 0, "Opening the link writes:\n" + string.Join("\n", writes));
    }

    [Fact]
    public async Task Personal_link_shows_only_own_data_and_the_answer_waits_for_review()
    {
        await using var app = new App(pg);
        await app.ListAsync(Header + Anna + "2;Bert;Berger;bert@example.org;;;;;;;\n");
        var anna = await app.IdAsync("Anna Muster");
        await app.DecideAsync(anna, TakeoverStatus.Member, "Interne Notiz");
        Assert.Empty(await app.MailsAsync());
        Assert.Equal("anna@example.org", (await app.GetAsync($"/takeover/persons/{anna}/link-preview")).GetProperty("to").GetString());
        Assert.Empty(await app.MailsAsync());
        await app.PostAsync($"/takeover/persons/{anna}/link");
        var token = await app.TokenAsync("anna@example.org");
        Assert.DoesNotContain(token, JsonSerializer.Serialize(await app.DbAsync(db => db.TakeoverInvitations.AsNoTracking().ToListAsync())));

        var open = await app.CallAsync(HttpMethod.Post, "/takeover-completion/open", new { token }, null);
        var text = open.GetRawText();
        Assert.Equal("Testweg 1", open.GetProperty("data").GetProperty("street").GetString());
        Assert.All(new[] { "Interne Notiz", "Liste", "Bert", "bert@", anna }, hidden => Assert.DoesNotContain(hidden, text));

        var version = open.GetProperty("textVersion").GetString();
        await app.FailsAsync(HttpMethod.Post, "/takeover-completion/submit", Form(token, new { textVersion = version, statutesAccepted = false, city = "" }), "Statuten", null);
        await app.FailsAsync(HttpMethod.Post, "/takeover-completion/submit", Form(token, new { textVersion = "alt" }), "geändert", null);
        var sent = await app.CallAsync(HttpMethod.Post, "/takeover-completion/submit", Form(token, new { textVersion = version }), null);
        Assert.False(sent.GetProperty("waitingForGuardian").GetBoolean());

        // The link shows nothing any more, the token is gone from the mail, and nothing changed at a member.
        open = await app.CallAsync(HttpMethod.Post, "/takeover-completion/open", new { token }, null);
        Assert.True(open.GetProperty("done").GetBoolean());
        Assert.DoesNotContain("Anna", open.GetRawText());
        Assert.DoesNotContain(token, (await app.MailsAsync()).Single().Body);
        Assert.Equal(0, await app.DbAsync(db => db.Members.CountAsync()));

        await app.FailsAsync(HttpMethod.Post, "/takeover/execute", new { personIds = new[] { anna }, stamp = "x" }, "widersprüchliche");
        await app.PostAsync($"/takeover/persons/{anna}/review", new { accept = true });
        Assert.Equal("Neuer Weg 5, 9020 Klagenfurt", (await app.FieldAsync(anna, TakeoverField.Address)).GetProperty("display").GetString());
        await app.TakeOverAsync(null, anna);
        var m = await app.DbAsync(db => db.Members.AsNoTracking().SingleAsync());
        Assert.Equal(("Neuer Weg 5", "OE8XYZ", Start), (m.Street, m.CallSign, m.PrivacyConsentAt!.Value));
        var declarations = await app.DbAsync(db => db.Declarations.AsNoTracking().Where(d => d.MemberId == m.Id).ToListAsync());
        Assert.Equal([(DeclarationKind.Statutes, "T1"), (DeclarationKind.Privacy, version!.Split('/')[1])], declarations.OrderBy(d => d.Kind).Select(d => (d.Kind, d.TextVersion)));
    }

    [Fact]
    public async Task Answer_without_contradiction_still_needs_the_review()
    {
        await using var app = new App(pg);
        await app.ListAsync("Vorname;Nachname;E-Mail\nAnna;Muster;anna@example.org\n");
        var anna = await app.IdAsync("Anna Muster");
        await app.DecideAsync(anna, TakeoverStatus.Member);
        await app.PostAsync($"/takeover/persons/{anna}/link");
        var token = await app.TokenAsync("anna@example.org");
        await app.CallAsync(HttpMethod.Post, "/takeover-completion/submit", Form(token, new { textVersion = await VersionAsync(app, token) }), null);
        await app.FailsAsync(HttpMethod.Post, "/takeover/execute", new { stamp = "x" }, "noch niemand geprüft");
        await app.PostAsync($"/takeover/persons/{anna}/review", new { accept = false });
        await app.TakeOverAsync();
    }

    [Fact]
    public async Task Links_that_do_not_work_all_answer_the_same()
    {
        await using var app = new App(pg);
        await app.ListAsync(Header + Anna);
        var anna = await app.IdAsync("Anna Muster");
        async Task<string> ErrorAsync(string? token)
        {
            var r = await app.RawAsync(HttpMethod.Post, "/takeover-completion/open", new { token }, null);
            return $"{(int)r.StatusCode} {await r.Content.ReadAsStringAsync()}";
        }
        var unknown = await ErrorAsync(new string('a', 43));
        Assert.StartsWith("422", unknown);
        await app.PostAsync($"/takeover/persons/{anna}/link");
        var first = await app.TokenAsync("anna@example.org");
        app.Clock.Now += TimeSpan.FromMinutes(1);
        await app.PostAsync($"/takeover/persons/{anna}/link");
        var second = await app.TokenAsync("anna@example.org");
        Assert.Equal(unknown, await ErrorAsync(first));       // replaced
        Assert.Equal(unknown, await ErrorAsync(null));
        Assert.Single(await app.MailsAsync());                // the replaced mail was not sent yet and is not sent any more
        await app.ChooseAsync(anna, TakeoverField.Email, "neu@example.org");
        Assert.Equal(unknown, await ErrorAsync(second));      // sent to an address that is no longer valid
        await app.PostAsync($"/takeover/persons/{anna}/link");
        var third = await app.TokenAsync("neu@example.org");
        Assert.NotEqual(unknown, await ErrorAsync(third));
        app.Clock.Now += TimeSpan.FromDays(15);
        Assert.Equal(unknown, await ErrorAsync(third));       // expired
        await app.RunJobAsync();
        Assert.DoesNotContain(await app.MailsAsync(), m => m.Body.Contains(third));
    }

    [Fact]
    public async Task Link_is_refused_where_it_makes_no_sense_and_limited_per_address()
    {
        await using var app = new App(pg);
        var member = await app.MemberAsync("Anna", "Muster", "anna@example.org");
        await app.ListAsync(Header + Anna + "2;Bert;Berger;;;;;;;;\n3;Clara;Muster;anna@example.org;;;;;;;\n");
        await app.FailsAsync(HttpMethod.Post, $"/takeover/persons/{await app.IdAsync("Bert Berger")}/link", null, "keine E-Mail");
        var clara = await app.IdAsync("Clara Muster");
        Assert.Contains("Anna Muster", (await app.GetAsync($"/takeover/persons/{clara}/link-preview")).GetProperty("warnings").GetRawText());
        for (var i = 0; i < 3; i++) await app.PostAsync($"/takeover/persons/{clara}/link");
        await app.FailsAsync(HttpMethod.Post, $"/takeover/persons/{clara}/link", null, "24 Stunden");
        var anna = await app.IdAsync("Anna Muster");
        await app.PostAsync("/takeover/duplicates/confirm", new { personId = anna, target = "Member", targetId = member.Id });
        await app.FailsAsync(HttpMethod.Post, $"/takeover/persons/{anna}/link", null, "schon Mitglied");
        await app.DecideAsync(clara, TakeoverStatus.NotMember);
        await app.FailsAsync(HttpMethod.Post, $"/takeover/persons/{clara}/link", null, "kein Mitglied");
        Assert.Empty(await app.MailsAsync());
    }

    [Fact]
    public async Task Minor_needs_the_guardian()
    {
        await using var app = new App(pg);
        await app.ListAsync("Vorname;Nachname;E-Mail\nAnna;Muster;anna@example.org\n");
        var anna = await app.IdAsync("Anna Muster");
        await app.PostAsync($"/takeover/persons/{anna}/link");
        var token = await app.TokenAsync("anna@example.org");
        var v = await VersionAsync(app, token);
        await app.FailsAsync(HttpMethod.Post, "/takeover-completion/submit", Form(token, new { textVersion = v, birthDate = "2012-05-05" }), "erziehungsberechtigten", null);
        await app.FailsAsync(HttpMethod.Post, "/takeover-completion/submit", Form(token, new { textVersion = v, birthDate = "2012-05-05", guardianName = "Gerda Muster", guardianEmail = "Anna@example.org" }), "andere E-Mail", null);
        var sent = await app.CallAsync(HttpMethod.Post, "/takeover-completion/submit", Form(token, new { textVersion = v, birthDate = "2012-05-05", guardianName = "Gerda Muster", guardianEmail = "gerda@example.org" }), null);
        Assert.True(sent.GetProperty("waitingForGuardian").GetBoolean());
        Assert.Equal(1, await app.DbAsync(db => db.TakeoverRows.CountAsync()));

        var guardian = await app.TokenAsync("gerda@example.org");
        Assert.Contains("Neuer Weg 5", (await app.CallAsync(HttpMethod.Post, "/takeover-completion/open", new { token = guardian }, null)).GetProperty("details").GetRawText());
        await app.FailsAsync(HttpMethod.Post, "/takeover-completion/confirm", new { token }, "ungültig", null);        // not with the child's link
        await app.CallAsync(HttpMethod.Post, "/takeover-completion/confirm", new { token = guardian }, null);
        await app.CallAsync(HttpMethod.Post, "/takeover-completion/confirm", new { token = guardian }, null);
        Assert.Equal(2, await app.DbAsync(db => db.TakeoverRows.CountAsync()));
        Assert.Null(await app.DbAsync(db => db.TakeoverInvitations.Select(i => i.Answers).SingleAsync()));
        Assert.Equal("ToReview", (await app.GetAsync($"/takeover/persons/{anna}")).GetProperty("link").GetProperty("state").GetString());
        var used = await app.CallAsync(HttpMethod.Post, "/takeover-completion/open", new { token = guardian }, null);
        Assert.True(used.GetProperty("done").GetBoolean());
        Assert.DoesNotContain("Neuer Weg", used.GetRawText());
        Assert.Equal(0, used.GetProperty("declarations").GetArrayLength()); // what was agreed to, e.g. photos
    }

    // UC-T-04: takeover

    [Fact]
    public async Task Takeover_creates_members_without_claims_mails_or_invitations()
    {
        await using var app = new App(pg);
        await app.MemberAsync("Paula", "Test", "paula@example.org", m => m.Number = 41);
        await app.ListAsync(Header + Anna + "2;Bert;Muster;;;;;;;;\n3;Clara;Huber;clara@example.org;;;;;;;\n");
        var (anna, bert, clara) = (await app.IdAsync("Anna Muster"), await app.IdAsync("Bert Muster"), await app.IdAsync("Clara Huber"));
        await app.DecideAsync(anna, TakeoverStatus.Member);
        await app.DecideAsync(bert, TakeoverStatus.Member);
        await app.ChooseAsync(anna, TakeoverField.FeeCategory, "family");
        await app.PutAsync($"/takeover/persons/{bert}/membership", new { memberType = "Supporting", householdPersonId = anna });
        await app.FailsAsync(HttpMethod.Put, $"/takeover/persons/{anna}/membership", new { memberType = "Supporting", householdPersonId = bert }, "anderen Haushalt");
        // The head has to come first.
        var alone = await app.PostAsync("/takeover/preview", new { personIds = new[] { bert } });
        Assert.Contains("Hauptmitglied", alone.GetProperty("items")[0].GetProperty("problems")[0].GetString());

        var preview = await app.PostAsync("/takeover/preview", new { });
        var items = preview.GetProperty("items").EnumerateArray().ToDictionary(i => i.GetProperty("name").GetString()!);
        Assert.Contains("40,00", items["Anna Muster"].GetProperty("fee").GetString());
        Assert.Contains("Hauptmitglied", items["Bert Muster"].GetProperty("fee").GetString());
        Assert.Equal(("01.03.2020", "unbekannt"), (items["Anna Muster"].GetProperty("entryDate").GetString(), items["Bert Muster"].GetProperty("entryDate").GetString()));
        await app.FailsAsync(HttpMethod.Post, "/takeover/execute", new { stamp = "alt" }, "Vorschau");
        Assert.Equal(1, await app.DbAsync(db => db.Members.CountAsync()));

        var result = await app.TakeOverAsync();
        Assert.Equal((2, false), (result.GetProperty("created").GetInt32(), result.GetProperty("deletedEverything").GetBoolean()));
        var members = await app.DbAsync(db => db.Members.AsNoTracking().Where(m => m.TakenOverAt != null).OrderBy(m => m.Number).ToListAsync());
        Assert.Equal([("Anna", 42, "family"), ("Bert", 43, "family")], members.Select(m => (m.FirstName, m.Number!.Value, m.FeeCategory)));
        Assert.All(members, m => Assert.Equal((MemberStatus.Active, MemberType.Supporting, Start, "tester", null), (m.Status, m.Type, m.TakenOverAt!.Value, m.TakenOverBy, m.AppliedOn)));
        Assert.Equal((new DateOnly(2020, 3, 1), null, members[0].Id), (members[0].EntryDate!.Value, members[1].EntryDate, members[1].HouseholdHeadId!.Value));
        Assert.Equal((0, 0), await app.DbAsync(async db => (await db.FeeClaims.CountAsync(), await db.OnboardingItems.CountAsync())));
        Assert.Empty(await app.MailsAsync());
        // The automatic invitation never picks them up; a person invites them.
        await app.ScopeAsync(async s => { foreach (var job in s.GetServices<IDailyMemberJob>()) await job.RunAsync(); return 0; });
        Assert.DoesNotContain(await app.MailsAsync(), m => m.To == "anna@example.org");
        Assert.Equal(2, (await app.GetAsync("/takeover/members")).GetArrayLength());
        // The fee run does what the preview said.
        var lines = await app.ScopeAsync(s => s.GetRequiredService<FeeService>().PreviewAsync(2027, new(2027, 3, 1)));
        Assert.Equal([30m, 40m], lines.Select(l => l.Amount).Order());

        // Only Clara is left; the same file does not bring the others back.
        Assert.Single(await app.PersonsAsync());
        Assert.DoesNotContain("Anna", JsonSerializer.Serialize(await app.DbAsync(db => db.TakeoverRows.ToListAsync())));
        var source = (await app.GetAsync("/takeover")).GetProperty("sources")[0].GetProperty("id").GetString()!;
        await app.ImportAsync(source, Header + Anna + "2;Bert;Muster;;;;;;;;\n3;Clara;Huber;clara@example.org;;;;;;;\n");
        Assert.Single(await app.PersonsAsync());

        // The last decision empties the staging area.
        await app.DecideAsync(clara, TakeoverStatus.Member);
        Assert.True((await app.TakeOverAsync()).GetProperty("deletedEverything").GetBoolean());
        Assert.Equal(0, await app.StagedAsync());
    }

    [Fact]
    public async Task Existing_member_is_updated_not_duplicated()
    {
        await using var app = new App(pg);
        var member = await app.MemberAsync("Anna", "Muster", "alt@example.org", m => { m.Type = MemberType.Ordinary; m.Phone = "+436601234567"; m.EntryDate = new(2019, 1, 1); });
        await app.ListAsync(Header + Anna);
        var anna = await app.IdAsync("Anna Muster");
        await app.DecideAsync(anna, TakeoverStatus.Member);
        await app.FailsAsync(HttpMethod.Post, "/takeover/execute", new { stamp = "x" }, "Dublette");
        await app.PostAsync("/takeover/duplicates/confirm", new { personId = anna, target = "Member", targetId = member.Id });
        await app.FailsAsync(HttpMethod.Post, "/takeover/execute", new { stamp = "x" }, "E-Mail: widersprüchliche");
        await app.ChooseAsync(anna, TakeoverField.Email, "anna@example.org");
        await app.FailsAsync(HttpMethod.Put, $"/takeover/persons/{anna}/choices/EntryDate", new { value = "2020-03-01" }, "nicht geändert");
        var item = (await app.PostAsync("/takeover/preview", new { })).GetProperty("items")[0];
        Assert.Equal("Update", item.GetProperty("action").GetString());
        var email = item.GetProperty("changes").EnumerateArray().Single(c => c.GetProperty("label").GetString() == "E-Mail");
        Assert.Equal(("alt@example.org", "anna@example.org"), (email.GetProperty("from").GetString(), email.GetProperty("to").GetString()));
        Assert.DoesNotContain(item.GetProperty("changes").EnumerateArray(), c => c.GetProperty("label").GetString() == "Telefon");

        Assert.Equal(1, (await app.TakeOverAsync()).GetProperty("updated").GetInt32());
        var m = await app.DbAsync(db => db.Members.AsNoTracking().SingleAsync());
        Assert.Equal(("anna@example.org", "Testweg 1", MemberType.Ordinary, new DateOnly(2019, 1, 1), null), (m.Email, m.Street, m.Type, m.EntryDate!.Value, m.TakenOverAt));
    }

    [Fact]
    public async Task Former_members_and_open_applications_are_blocked()
    {
        await using var app = new App(pg);
        var left = await app.MemberAsync("Anna", "Muster", "anna@example.org", m => { m.Status = MemberStatus.Left; m.ExitDate = new(2026, 6, 1); });
        await app.ListAsync(Header + Anna);
        var anna = await app.IdAsync("Anna Muster");
        await app.DecideAsync(anna, TakeoverStatus.Member);
        await app.PostAsync("/takeover/duplicates/confirm", new { personId = anna, target = "Member", targetId = left.Id });
        await app.FailsAsync(HttpMethod.Post, "/takeover/execute", new { stamp = "x" }, "ausgetreten");
        await app.PostAsync($"/takeover/persons/{anna}/unlink");
        await app.PostAsync("/takeover/duplicates/reject", new { personId = anna, target = "Member", targetId = left.Id });
        await app.TakeOverAsync();
        Assert.Equal(2, await app.DbAsync(db => db.Members.CountAsync()));
    }

    [Fact]
    public async Task Resolution_is_checked_and_needed_for_other_member_types()
    {
        await using var app = new App(pg);
        var (old, fresh, rejected) = (new Resolution { Number = 1, Date = new(2026, 5, 1), Title = "Alt", Outcome = ResolutionOutcome.Adopted },
            new Resolution { Number = 2, Date = new(2026, 12, 12), Title = "Liste bestätigt", Outcome = ResolutionOutcome.Adopted },
            new Resolution { Number = 3, Date = new(2026, 12, 12), Title = "Nein", Outcome = ResolutionOutcome.Rejected });
        await app.DbAsync(db => { db.Resolutions.AddRange(old, fresh, rejected); return db.SaveChangesAsync(); });
        await app.ListAsync(Header + Anna);
        var anna = await app.IdAsync("Anna Muster");
        await app.DecideAsync(anna, TakeoverStatus.Member);
        await app.PutAsync($"/takeover/persons/{anna}/membership", new { memberType = "Ordinary" });
        await app.FailsAsync(HttpMethod.Post, "/takeover/execute", new { stamp = "x" }, "Beschluss");
        await app.FailsAsync(HttpMethod.Post, "/takeover/preview", new { resolutionId = old.Id }, "älter");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await app.RawAsync(HttpMethod.Post, "/takeover/preview", new { resolutionId = rejected.Id })).StatusCode);
        await app.TakeOverAsync(fresh.Id);
        var m = await app.DbAsync(db => db.Members.AsNoTracking().SingleAsync());
        Assert.Equal((MemberType.Ordinary, fresh.Id), (m.Type, m.TakeoverResolutionId!.Value));
        Assert.Equal("P-2026-002", (await app.GetAsync("/takeover/members"))[0].GetProperty("resolution").GetString());
    }

    [Fact]
    public async Task Honorary_members_follow_the_type_rules_and_pay_no_fee()
    {
        await using var app = new App(pg, ("Club:MemberTypes:Honorary:DecidedBy", "GeneralAssembly"));
        var praesidium = new Resolution { Number = 1, Date = new(2026, 12, 12), Title = "Liste", Outcome = ResolutionOutcome.Adopted };
        var assembly = new Resolution { Number = 1, Date = new(2026, 12, 12), Title = "Ehrenmitglieder", Outcome = ResolutionOutcome.Adopted, Body = ResolutionBody.GeneralAssembly };
        await app.DbAsync(db => { db.Resolutions.AddRange(praesidium, assembly); return db.SaveChangesAsync(); });
        await app.ListAsync(Header + Anna + "2;Bert;Berger;;;;;;;;\n");
        var (anna, bert) = (await app.IdAsync("Anna Muster"), await app.IdAsync("Bert Berger"));
        await app.DecideAsync(anna, TakeoverStatus.Member);
        await app.DecideAsync(bert, TakeoverStatus.Member);
        await app.PutAsync($"/takeover/persons/{anna}/membership", new { memberType = "Honorary" });
        await app.PutAsync($"/takeover/persons/{bert}/membership", new { memberType = "Supporting", householdPersonId = anna });

        async Task<JsonElement> ItemAsync(string name, Guid? resolutionId) =>
            (await app.PostAsync("/takeover/preview", new { resolutionId })).GetProperty("items").EnumerateArray().Single(i => i.GetProperty("name").GetString() == name);
        foreach (var id in new Guid?[] { null, praesidium.Id })
            Assert.Contains("Generalversammlung", (await ItemAsync("Anna Muster", id)).GetProperty("problems").GetRawText());
        Assert.Contains("zahlt keinen Beitrag", (await ItemAsync("Bert Berger", assembly.Id)).GetProperty("problems").GetRawText());
        await app.PutAsync($"/takeover/persons/{bert}/membership", new { memberType = "Supporting" });
        Assert.Contains("Ehrenmitglieder zahlen keinen Beitrag", (await ItemAsync("Anna Muster", assembly.Id)).GetProperty("fee").GetString());

        await app.TakeOverAsync(assembly.Id);
        var lines = await app.ScopeAsync(s => s.GetRequiredService<FeeService>().PreviewAsync(2027, new(2027, 3, 1)));
        Assert.Equal(["Bert Berger"], lines.Select(l => l.Name));
        // The resolution of the list cannot be used again for another change of the type.
        var member = await app.DbAsync(db => db.Members.AsNoTracking().SingleAsync(m => m.FirstName == "Anna"));
        await app.FailsAsync(HttpMethod.Post, $"/members/{member.Id}/type", new { type = "Ordinary", resolutionId = assembly.Id }, "bereits verwendet");
    }

    [Fact]
    public async Task Unknown_entry_date_can_be_entered_later()
    {
        await using var app = new App(pg);
        var admitted = await app.MemberAsync("Paula", "Test", "paula@example.org");
        await app.ListAsync("Vorname;Nachname;Geburtsdatum\nAnna;Muster;1.2.1985\n");
        await app.DecideAsync(await app.IdAsync("Anna Muster"), TakeoverStatus.Member);
        await app.TakeOverAsync();
        var id = await app.DbAsync(db => db.Members.Where(m => m.TakenOverAt != null).Select(m => m.Id).SingleAsync());
        Assert.Contains(";unbekannt;", await (await app.RawAsync(HttpMethod.Get, "/members/export.csv")).Content.ReadAsStringAsync());

        var url = $"/members/{id}/entry-date";
        foreach (var role in new[] { "mitglied", "kassier", "rechnungspruefer" })
            Assert.Equal(HttpStatusCode.Forbidden, (await app.RawAsync(HttpMethod.Put, url, new { date = "2020-03-01" }, role)).StatusCode);
        await app.FailsAsync(HttpMethod.Put, url, new { date = "2026-12-13" }, "ungültig");
        await app.FailsAsync(HttpMethod.Put, url, new { date = "1980-01-01" }, "Geburtsdatum");
        app.Clock.Now += TimeSpan.FromDays(30);
        await app.FailsAsync(HttpMethod.Put, url, new { date = "2026-12-20" }, "nach der Übernahme");
        Assert.Equal("2020-03-01", (await app.PutAsync(url, new { date = "2020-03-01" })).GetProperty("entryDate").GetString());
        await app.PutAsync(url, new { date = "2019-03-01" });
        await app.PutAsync(url, new { date = (string?)null });
        Assert.Null(await app.DbAsync(db => db.Members.Where(m => m.Id == id).Select(m => m.EntryDate).SingleAsync()));
        var log = await app.DbAsync(db => db.AuditEntries.Where(a => a.EntityId == id && a.Action == "Modified").ToListAsync());
        Assert.Equal((3, "tester"), (log.Count(a => a.Changes.Contains("EntryDate")), log[^1].Actor));
        // A date from an admission in the app stays as it is.
        await app.FailsAsync(HttpMethod.Put, $"/members/{admitted.Id}/entry-date", new { date = "2020-03-01" }, "Aufnahme in der App");
    }

    [Fact]
    public async Task Dates_follow_the_club_time_shortly_after_local_midnight()
    {
        await using var app = new App(pg);
        app.Clock.Now = new(2026, 12, 12, 23, 30, 0, TimeSpan.Zero); // 13 December, 00:30 in Vienna
        var (before, after) = (new Resolution { Number = 1, Date = new(2026, 12, 12), Title = "Vortag", Outcome = ResolutionOutcome.Adopted },
            new Resolution { Number = 2, Date = new(2026, 12, 13), Title = "Heute", Outcome = ResolutionOutcome.Adopted });
        await app.DbAsync(db => { db.Resolutions.AddRange(before, after); return db.SaveChangesAsync(); });
        await app.ListAsync("Vorname;Nachname;Eintritt\nAnna;Muster;13.12.2026\n");
        await app.DecideAsync(await app.IdAsync("Anna Muster"), TakeoverStatus.Member);
        await app.FailsAsync(HttpMethod.Post, "/takeover/preview", new { resolutionId = before.Id }, "älter");
        await app.TakeOverAsync(after.Id);
        var m = await app.DbAsync(db => db.Members.AsNoTracking().SingleAsync());
        Assert.Equal(new DateOnly(2026, 12, 13), m.EntryDate);
        await app.PutAsync($"/members/{m.Id}/entry-date", new { date = "2026-12-13" });
        await app.FailsAsync(HttpMethod.Put, $"/members/{m.Id}/entry-date", new { date = "2026-12-14" }, "ungültig");
    }

    // Deletion and audit

    [Fact]
    public async Task Everything_is_deleted_after_the_period()
    {
        await using var app = new App(pg);
        await app.ListAsync(Header + Anna + "2;Bert;Muster;anna@example.org;;;;;;;\n");
        var (anna, bert) = (await app.IdAsync("Anna Muster"), await app.IdAsync("Bert Muster"));
        await app.PostAsync("/takeover/duplicates/reject", new { personId = anna, target = "Row", targetId = bert });
        await app.PostAsync($"/takeover/persons/{anna}/link");
        await app.DecideAsync(bert, TakeoverStatus.NotMember);
        Assert.False((await app.GetAsync("/takeover")).GetProperty("deletionSoon").GetBoolean());
        app.Clock.Now = Start.AddDays(77);
        Assert.True((await app.GetAsync("/takeover")).GetProperty("deletionSoon").GetBoolean());
        app.Clock.Now = Start.AddDays(89);
        await app.RunJobAsync();
        Assert.NotEqual(0, await app.StagedAsync());
        app.Clock.Now = Start.AddDays(90);
        Assert.Equal(2, await app.RunJobAsync());
        Assert.Equal(0, await app.StagedAsync());
        Assert.Equal((0, 0), await app.DbAsync(async db => (await db.OutboxMails.CountAsync(), await db.SentMails.CountAsync())));
        Assert.Equal(0, await app.RunJobAsync());
    }

    [Fact]
    public async Task Audit_log_keeps_no_staged_personal_data()
    {
        await using var app = new App(pg);
        var id = await app.ListAsync(Header + Anna);
        var anna = await app.IdAsync("Anna Muster");
        await app.ChooseAsync(anna, TakeoverField.Phone, "0664 7654321");
        await app.DecideAsync(anna, TakeoverStatus.Open, "Geheimnotiz");
        await app.PostAsync($"/takeover/persons/{anna}/link");
        var token = await app.TokenAsync("anna@example.org");
        await app.CallAsync(HttpMethod.Post, "/takeover-completion/submit", Form(token, new { textVersion = await VersionAsync(app, token) }), null);
        await app.DecideAsync(anna, TakeoverStatus.NotMember);
        await app.CallAsync(HttpMethod.Delete, $"/takeover/sources/{id}");
        await app.CallAsync(HttpMethod.Delete, "/takeover");
        Assert.Equal(0, await app.StagedAsync());
        var entries = await app.DbAsync(db => db.AuditEntries.AsNoTracking().ToListAsync());
        Assert.True(entries.Select(e => e.Entity).Distinct().Count() >= 4);
        var log = string.Concat(entries.Select(e => e.Changes));
        Assert.All(new[] { "Anna", "Muster", "example.org", "7654321", "Geheimnotiz", "Testweg", "Neuer Weg", "1985-02-01", "OE8XYZ", TakeoverValues.Hash(token) }, s => Assert.DoesNotContain(s, log));
    }

    [Fact]
    public async Task Deleting_one_source_keeps_people_known_from_others()
    {
        await using var app = new App(pg);
        var first = await app.ListAsync(Header + Anna + "2;Bert;Berger;;;;;;;;\n");
        await app.ListAsync("Vorname;Nachname;E-Mail\nAnna;Muster;anna@example.org\n", "Zweite");
        var (a, b) = (await app.IdAsync("Anna Muster", "Liste"), await app.IdAsync("Anna Muster", "Zweite"));
        await app.PostAsync("/takeover/duplicates/confirm", new { personId = a, target = "Row", targetId = b });
        await app.CallAsync(HttpMethod.Delete, $"/takeover/sources/{first}");
        var left = Assert.Single(await app.PersonsAsync());
        Assert.Equal(["Zweite"], left.GetProperty("sources").EnumerateArray().Select(s => s.GetString()));
        Assert.Equal(JsonValueKind.Null, left.GetProperty("callSign").ValueKind);
    }

    // Review

    [Fact]
    public async Task Every_takeover_endpoint_is_closed_for_others()
    {
        await using var app = new App(pg);
        var endpoints = app.Factory.Services.GetServices<Microsoft.AspNetCore.Routing.EndpointDataSource>().SelectMany(s => s.Endpoints).OfType<Microsoft.AspNetCore.Routing.RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText!.TrimStart('/').StartsWith("api/takeover", StringComparison.Ordinal)).Distinct().ToList();
        var open = endpoints.Where(e => e.Metadata.GetMetadata<Microsoft.AspNetCore.Authorization.IAllowAnonymous>() is not null).Select(e => e.RoutePattern.RawText!.Split('/')[^1]).Order();
        Assert.Equal(["confirm", "open", "submit"], open);
        var closed = endpoints.Where(e => e.Metadata.GetMetadata<Microsoft.AspNetCore.Authorization.IAllowAnonymous>() is null).ToList();
        Assert.True(closed.Count >= 25);
        Assert.All(closed, e => Assert.Contains(e.Metadata.GetOrderedMetadata<Microsoft.AspNetCore.Authorization.IAuthorizeData>(), a => a.Policy == Policies.Praesidium));
    }

    [Fact]
    public async Task Undone_merge_leaves_no_value_of_the_other_person_behind()
    {
        await using var app = new App(pg);
        await app.ListAsync("Vorname;Nachname;E-Mail;Telefon\nAnna;Muster;anna@example.org;0660 1111111\nBerta;Muster;berta@example.org;0660 2222222\n");
        var (a, b) = (await app.IdAsync("Anna Muster"), await app.IdAsync("Berta Muster"));
        await app.PostAsync("/takeover/duplicates/confirm", new { personId = a, target = "Row", targetId = b });
        app.Clock.Now += TimeSpan.FromMinutes(1);
        await app.ChooseAsync(a, TakeoverField.Email, "berta@example.org");
        await app.ChooseAsync(a, TakeoverField.Phone, "0660 3333333");
        await app.PostAsync($"/takeover/persons/{a}/split", new { personId = b });
        // Otherwise the personal link of Anna would go to Berta.
        Assert.Equal("anna@example.org", (await app.FieldAsync(a, TakeoverField.Email)).GetProperty("value").GetString());
        // A value that came from nobody's list was typed in for the person who stays.
        Assert.Equal("+436603333333", (await app.FieldAsync(a, TakeoverField.Phone)).GetProperty("value").GetString());
        Assert.Equal("berta@example.org", (await app.FieldAsync(b, TakeoverField.Email)).GetProperty("value").GetString());
    }

    [Fact]
    public async Task Undone_merge_gives_everybody_the_own_answers_back()
    {
        await using var app = new App(pg);
        await app.ListAsync("Vorname;Nachname;E-Mail\nAnna;Muster;anna@example.org\nBerta;Muster;berta@example.org\n");
        var (a, b) = (await app.IdAsync("Anna Muster"), await app.IdAsync("Berta Muster"));
        async Task AnswerAsync(string id, string email, string first, string city)
        {
            await app.PostAsync($"/takeover/persons/{id}/link");
            var token = await app.TokenAsync(email);
            await app.CallAsync(HttpMethod.Post, "/takeover-completion/submit", Form(token, new { textVersion = await VersionAsync(app, token), firstName = first, email, city }), null);
            await app.PostAsync($"/takeover/persons/{id}/review", new { accept = false });
        }
        await AnswerAsync(b, "berta@example.org", "Berta", "Graz");
        await app.PostAsync("/takeover/duplicates/confirm", new { personId = a, target = "Row", targetId = b });
        app.Clock.Now += TimeSpan.FromMinutes(1);
        await app.ChooseAsync(a, TakeoverField.Email, "anna@example.org");
        await AnswerAsync(a, "anna@example.org", "Anna", "Wien");
        await app.PostAsync($"/takeover/persons/{a}/split", new { personId = b });
        Assert.Contains("Wien", (await app.FieldAsync(a, TakeoverField.Address)).GetProperty("value").GetString());
        Assert.Contains("Graz", (await app.FieldAsync(b, TakeoverField.Address)).GetProperty("value").GetString());
    }

    [Fact]
    public async Task Two_people_linked_to_one_member_are_never_taken_over_together()
    {
        await using var app = new App(pg);
        var member = await app.MemberAsync("Paula", "Test", "paula@example.org");
        await app.ListAsync("Vorname;Nachname\nAnna;Muster\nBert;Berger\n");
        foreach (var name in new[] { "Anna Muster", "Bert Berger" })
        {
            var id = await app.IdAsync(name);
            await app.PostAsync("/takeover/duplicates/confirm", new { personId = id, target = "Member", targetId = member.Id });
            await app.ChooseAsync(id, TakeoverField.FirstName, name.Split(' ')[0]);
            await app.ChooseAsync(id, TakeoverField.LastName, name.Split(' ')[1]);
            await app.ChooseAsync(id, TakeoverField.Email, name.Split(' ')[0].ToLowerInvariant() + "@example.org");
            await app.DecideAsync(id, TakeoverStatus.Member);
        }
        var items = (await app.PostAsync("/takeover/preview", new { })).GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(2, items.Count);
        Assert.All(items, i => Assert.Contains("Dublette", i.GetProperty("problems").GetRawText()));
    }

    [Fact]
    public async Task Parallel_takeovers_create_everybody_once()
    {
        await using var app = new App(pg);
        await app.ListAsync(Header + Anna + "2;Bert;Berger;bert@example.org;;;;;;;\n3;Clara;Huber;clara@example.org;;;;;;;\n");
        await app.DecideAsync(await app.IdAsync("Anna Muster"), TakeoverStatus.Member);
        await app.DecideAsync(await app.IdAsync("Bert Berger"), TakeoverStatus.Member);
        var stamp = (await app.PostAsync("/takeover/preview", new { })).GetProperty("stamp").GetString();
        var answers = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => app.RawAsync(HttpMethod.Post, "/takeover/execute", new { stamp })));
        Assert.Equal(1, answers.Count(a => a.StatusCode == HttpStatusCode.OK));
        Assert.Equal(5, answers.Count(a => a.StatusCode == HttpStatusCode.UnprocessableEntity));
        Assert.Equal([1, 2], await app.DbAsync(db => db.Members.OrderBy(m => m.Number).Select(m => m.Number!.Value).ToListAsync()));
    }

    [Fact]
    public async Task Preview_shows_no_household_change_for_an_existing_member_and_warns_about_a_single_fee()
    {
        await using var app = new App(pg);
        var (head, existing) = (await app.MemberAsync("Paula", "Test", "paula@example.org"), await app.MemberAsync("Anna", "Muster", "anna@example.org"));
        await app.ListAsync("Vorname;Nachname;E-Mail\nAnna;Muster;anna@example.org\nBert;Berger;bert@example.org\n");
        var (anna, bert) = (await app.IdAsync("Anna Muster"), await app.IdAsync("Bert Berger"));
        foreach (var id in new[] { anna, bert })
        {
            await app.PutAsync($"/takeover/persons/{id}/membership", new { memberType = "Supporting", householdMemberId = head.Id });
            await app.DecideAsync(id, TakeoverStatus.Member);
        }
        await app.PostAsync("/takeover/duplicates/confirm", new { personId = anna, target = "Member", targetId = existing.Id });
        var items = (await app.PostAsync("/takeover/preview", new { })).GetProperty("items").EnumerateArray().ToDictionary(i => i.GetProperty("name").GetString()!);
        // The takeover leaves the household of an existing member alone, so the preview must not announce one.
        Assert.Equal(JsonValueKind.Null, items["Anna Muster"].GetProperty("household").ValueKind);
        Assert.Contains("Familienkategorie", items["Bert Berger"].GetProperty("hints").GetRawText());
    }
}
