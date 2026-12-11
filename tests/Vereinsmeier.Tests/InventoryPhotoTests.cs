using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Vereinsmeier.Api.Inventory;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Tests;

public class PhotoSniffTests
{
    [Theory]
    [InlineData(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }, "image/jpeg")]
    [InlineData(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0 }, "image/png")]
    [InlineData(new byte[] { (byte)'R', (byte)'I', (byte)'F', (byte)'F', 1, 2, 3, 4, (byte)'W', (byte)'E', (byte)'B', (byte)'P' }, "image/webp")]
    [InlineData(new byte[] { 0, 0, 0, 24, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'h', (byte)'e', (byte)'i', (byte)'c' }, "image/heic")]
    [InlineData(new byte[] { (byte)'<', (byte)'s', (byte)'v', (byte)'g' }, null)]
    [InlineData(new byte[] { (byte)'%', (byte)'P', (byte)'D', (byte)'F', (byte)'-' }, null)]
    public void Detects_type_from_content(byte[] content, string? type) => Assert.Equal(type, InventoryPhotoService.Sniff(content));
}

[Trait("Category", "Integration")]
public class InventoryPhotoTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private static HttpRequestMessage As(HttpMethod m, string url)
    {
        var r = new HttpRequestMessage(m, url);
        r.Headers.Add("X-Test-Roles", "praesident");
        r.Headers.Add("X-Test-Amr", "pwd,otp");
        return r;
    }

    private static ByteArrayContent Part(byte[] bytes, string type)
    {
        var c = new ByteArrayContent(bytes);
        c.Headers.ContentType = new MediaTypeHeaderValue(type);
        return c;
    }

    private static readonly System.Text.Json.JsonSerializerOptions Json = new(System.Text.Json.JsonSerializerDefaults.Web)
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };

    private static readonly byte[] Png = File.ReadAllBytes(DocumentBrandingTests.DummyLogo());
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0, 16, (byte)'J', (byte)'F', (byte)'I', (byte)'F', 0, 1, 2, 3];

    [Fact]
    public async Task Upload_replace_and_delete_a_photo_with_audit()
    {
        var root = Directory.CreateTempSubdirectory("vm-photo").FullName;
        var csb = new Npgsql.NpgsqlConnectionStringBuilder(pg.Container.GetConnectionString()) { Database = "p" + Guid.NewGuid().ToString("N") };
        await using var f = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("ConnectionStrings:Db", csb.ConnectionString);
            b.UseSetting("VM_ROLE", "api");
            b.UseSetting("Db:MigrateOnStart", "true");
            b.UseSetting("Storage:Root", root);
            b.ConfigureServices(s => s.AddAuthentication(o =>
            {
                o.DefaultAuthenticateScheme = "test";
                o.DefaultChallengeScheme = "test";
            }).AddScheme<AuthenticationSchemeOptions, TestAuthHandler>("test", _ => { }));
        });
        var http = f.CreateClient();

        var create = As(HttpMethod.Post, "/api/inventory");
        create.Content = JsonContent.Create(new { name = "Handfunkgerät" });
        var item = await (await http.SendAsync(create)).Content.ReadFromJsonAsync<InventoryItem>(Json);
        var url = $"/api/inventory/{item!.Id}/photo";

        Assert.Equal(HttpStatusCode.NotFound, (await http.SendAsync(As(HttpMethod.Get, url))).StatusCode);

        // Not an image: rejected, even when the client claims image/png.
        var bad = As(HttpMethod.Put, url);
        bad.Content = new MultipartFormDataContent { { Part("<svg onload=alert(1)>"u8.ToArray(), "image/png"), "file", "x.png" } };
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await http.SendAsync(bad)).StatusCode);

        // Photo plus browser thumbnail.
        var up = As(HttpMethod.Put, url);
        up.Content = new MultipartFormDataContent { { Part(Png, "application/octet-stream"), "file", "foto.png" }, { Part(Jpeg, "image/jpeg"), "thumbnail", "thumb.jpg" } };
        var upRes = await http.SendAsync(up);
        Assert.Equal(HttpStatusCode.OK, upRes.StatusCode);
        var withPhoto = await upRes.Content.ReadFromJsonAsync<InventoryItem>(Json);
        Assert.Equal("image/png", withPhoto!.PhotoContentType);
        Assert.NotNull(withPhoto.ThumbnailKey);

        var get = await http.SendAsync(As(HttpMethod.Get, url));
        Assert.Equal("image/png", get.Content.Headers.ContentType?.MediaType);
        Assert.Equal(Png, await get.Content.ReadAsByteArrayAsync());
        var thumb = await http.SendAsync(As(HttpMethod.Get, url + "?thumbnail=true"));
        Assert.Equal("image/jpeg", thumb.Content.Headers.ContentType?.MediaType);

        // Replace with a HEIC photo without thumbnail: old files are removed.
        byte[] heic = [0, 0, 0, 24, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'h', (byte)'e', (byte)'i', (byte)'c', 0, 0, 0, 0];
        var replace = As(HttpMethod.Put, url);
        replace.Content = new MultipartFormDataContent { { Part(heic, "image/heic"), "file", "IMG_1.HEIC" } };
        Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(replace)).StatusCode);
        Assert.Single(Directory.GetFiles(Path.Combine(root, "inventory", item.Id.ToString())));
        Assert.Equal(HttpStatusCode.NotFound, (await http.SendAsync(As(HttpMethod.Get, url + "?thumbnail=true"))).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await http.SendAsync(As(HttpMethod.Delete, url))).StatusCode);
        Assert.Empty(Directory.GetFiles(Path.Combine(root, "inventory", item.Id.ToString())));
        Assert.Equal(HttpStatusCode.NotFound, (await http.SendAsync(As(HttpMethod.Get, url))).StatusCode);

        // Members without a Präsidium role cannot upload.
        var member = new HttpRequestMessage(HttpMethod.Put, url);
        member.Headers.Add("X-Test-Roles", "mitglied");
        member.Content = new MultipartFormDataContent { { Part(Png, "image/png"), "file", "foto.png" } };
        Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(member)).StatusCode);

        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<VereinsDb>();
        var audit = await db.AuditEntries.Where(a => a.EntityId == item.Id).OrderBy(a => a.Id).ToListAsync();
        Assert.Equal(4, audit.Count); // created, photo, replaced, deleted
        Assert.All(audit.Skip(1), a => Assert.Contains("PhotoKey", a.Changes));
        Assert.All(audit, a => Assert.Equal("tester", a.Actor));
    }
}
