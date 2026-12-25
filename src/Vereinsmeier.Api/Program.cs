using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Archive;
using Vereinsmeier.Api.Auditors;
using Vereinsmeier.Api.Cash;
using Vereinsmeier.Api.CircularMails;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Handover;
using Vereinsmeier.Api.Inventory;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Offices;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Privacy;
using Vereinsmeier.Api.Receipts;
using Vereinsmeier.Api.Recognition;
using Vereinsmeier.Api.Takeover;
using Vereinsmeier.Api.Tasks;

// Reads one PDF in a process of its own, see PdfContent.
if (args is [PdfContent.Argument, var maxPixels]) return await PdfContent.RunAsync(maxPixels);
if (args is [ArchivePdf.Argument, var page, var archivePixels]) return await ArchivePdf.RunAsync(page, archivePixels);
// Decodes one uploaded picture in a process of its own, see ImageContent.
if (args is [ImageContent.Argument, var edge, var quality, var sourcePixels]) return await ImageContent.RunAsync(edge, quality, sourcePixels);

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(o =>
{
    o.AddServerHeader = false;
    // Enough for every JSON request; endpoints that take files have their own limit.
    o.Limits.MaxRequestBodySize = RequestLimits.Default;
});

builder.Services.Configure<ClubOptions>(o =>
{
    // Binding appends to lists that have defaults; configured lists replace the defaults instead.
    var section = builder.Configuration.GetSection("Club");
    section.Bind(o);
    if (section.GetSection("FeeCategories").Exists()) o.FeeCategories = section.GetSection("FeeCategories").Get<List<FeeCategoryOption>>()!;
    OfficeEndpoints.BindFunctions(o.Offices, section);
    if (section.GetSection("Handover:StandardItems").Exists()) o.Handover.StandardItems = section.GetSection("Handover:StandardItems").Get<List<StandardHandoverItem>>()!;
    if (section.GetSection("DunningLevels").Exists()) o.DunningLevels = section.GetSection("DunningLevels").Get<List<DunningLevelOption>>()!;
    ClubBranding.Apply(o);
});
builder.Services.AddClubSettings();
builder.Services.AddHostedService<BrandingCheck>();
builder.Services.AddHostedService<FixedQuorumCheck>();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ICurrentActor, HttpActor>();
builder.Services.AddScoped<AuditInterceptor>();
builder.Services.AddDbContext<VereinsDb>((sp, o) => o
    .UseNpgsql(builder.Configuration.GetConnectionString("Db"))
    .UseSnakeCaseNamingConvention()
    .AddInterceptors(sp.GetRequiredService<AuditInterceptor>()));
builder.Services.AddSingleton<Vereinsmeier.Api.Help.HelpVideoStore>();
builder.Services.AddScoped<MemberService>();
builder.Services.AddScoped<ResolutionService>().AddScoped<DirectResolutionService>();
builder.Services.AddScoped<GovernanceService>();
builder.Services.AddScoped<AssemblyInvitationService>();
builder.Services.AddScoped<FeeService>().AddFeePeople();
builder.Services.AddScoped<CashService>().AddScoped<ReceiptLinkService>().AddScoped<ExpenseApprovalService>().AddScoped<EntryVoidService>().AddScoped<PaymentCorrectionService>();
builder.Services.AddScoped<YearEndService>().AddScoped<AuditService>();
builder.Services.AddScoped<InventoryService>().AddInventoryEditing();
builder.Services.AddScoped<FeeNotifier>();
builder.Services.Configure<MailOptions>(builder.Configuration.GetSection("Mail"));
builder.Services.AddOptions<ClubOptions>().PostConfigure<IConfiguration>((o, c) => o.Archive.RenderPath ??= Path.Combine(c["Storage:Root"] ?? Path.Combine(Path.GetTempPath(), "vereinsmeier"), "archive-work"));
builder.Services.AddSingleton<IFileStore>(new LocalFileStore(builder.Configuration["Storage:Root"] ?? Path.Combine(Path.GetTempPath(), "vereinsmeier")));
builder.Services.AddDataProtection()
    .SetApplicationName("vereinsmeier")
    .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(builder.Configuration["Storage:Root"] ?? Path.Combine(Path.GetTempPath(), "vereinsmeier"), "keys")));
builder.Services.AddScoped<IMailSender, OutboxMailSender>();
builder.Services.AddSingleton<IMailTransport, SmtpMailTransport>();
builder.Services.AddScoped<MailOutbox>();
builder.Services.AddScoped<ReceiptService>();
builder.Services.AddReceiptOcr(builder.Configuration);
builder.Services.AddScoped<InventoryPhotoService>();
builder.Services.AddSingleton<ReceiptMailbox>();
builder.Services.AddScoped<AccountLinkService>();
builder.Services.AddScoped<LoginRemovalService>();
builder.Services.AddScoped<SelfService>();
builder.Services.AddScoped<RetentionService>();

// First of the hosted services: with Db:RequireLimitedAccount nothing else may start before it.
builder.Services.AddHostedService<DatabaseAccountCheck>();

// VM_ROLE: "api" serves HTTP only, "worker" runs background jobs, "all" (default, for development) does both.
var role = builder.Configuration["VM_ROLE"] ?? "all";
if (role is "worker" or "all")
{
    builder.Services.AddHostedService<ReceiptMailboxWorker>();
    builder.Services.AddHostedService<DailyJobWorker>();
    builder.Services.AddHostedService<RetentionWorker>();
    builder.Services.AddHostedService<MailOutboxWorker>();
    builder.Services.AddHostedService<CircularClosingWorker>();
}
builder.Services.AddMemberLifecycle(runWorker: role is "worker" or "all");
builder.Services.AddScoped<PraesidiumMail>().AddOffices(runWorker: role is "worker" or "all").AddAuditors().AddHandover();
builder.Services.AddApplicationIntake().AddAdmission().AddOnboarding().AddTakeover().AddPrivacy().AddCircularMails().AddTasks().AddArchive(runWorker: role is "worker" or "all")
    .AddRecognition(builder.Configuration, runWorker: role is "worker" or "all");

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(o =>
    {
        o.Authority = builder.Configuration["Auth:Authority"];
        // In the cluster the API reads the signing keys from the internal Keycloak service;
        // the issuer in the tokens stays the public URL (Authority).
        if (builder.Configuration["Auth:MetadataAddress"] is { Length: > 0 } metadata)
        {
            o.MetadataAddress = metadata;
            o.TokenValidationParameters.ValidIssuer = builder.Configuration["Auth:Authority"];
        }
        o.Audience = builder.Configuration["Auth:Audience"];
        o.MapInboundClaims = false;
        // Internal metadata over plain HTTP inside the cluster needs Auth:RequireHttpsMetadata=false.
        o.RequireHttpsMetadata = builder.Configuration.GetValue("Auth:RequireHttpsMetadata", !builder.Environment.IsDevelopment());
        o.TokenValidationParameters.RoleClaimType = "role";
        o.TokenValidationParameters.NameClaimType = "preferred_username";
    });
builder.Services.AddTransient<IClaimsTransformation, KeycloakRoleClaims>();
builder.Services.AddAuthorization(Policies.Add);
builder.Services.AddSingleton(SecondFactorSettings.From(builder.Configuration)).AddSingleton<SecondFactorLog>().AddHostedService<SecondFactorStartup>();
builder.Services.AddSingleton<Microsoft.AspNetCore.Authorization.IAuthorizationHandler, MfaHandler>();
builder.Services.AddSingleton<Microsoft.AspNetCore.Authorization.IAuthorizationHandler, LinkedMemberHandler>();
builder.Services.AddSingleton<Microsoft.AspNetCore.Authorization.IAuthorizationHandler, AuditorTermHandler>();
builder.Services.AddSingleton<Microsoft.AspNetCore.Authorization.IAuthorizationMiddlewareResultHandler, MfaResultHandler>();
RateLimits.Add(builder.Services, builder.Configuration);
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter()));

var app = builder.Build();
ClubTime.UseZone(app.Configuration["Club:TimeZone"]);

if (role is "api" or "all" && !app.Services.GetRequiredService<TrustedProxies>().IsConfigured)
    app.Logger.LogWarning("RateLimit:TrustedProxies is not set. Set the addresses or networks of the reverse proxy, so that only "
        + "the proxy names the client address for the rate limits (README).");

app.UseExceptionHandler(new ExceptionHandlerOptions
{
    SuppressDiagnosticsCallback = c => ApiErrors.IsExpected(c.Exception),
    ExceptionHandler = ApiErrors.WriteAsync,
});
app.Use(async (ctx, next) =>
{
    ctx.Response.OnStarting(() =>
    {
        var h = ctx.Response.Headers;
        h.XContentTypeOptions = "nosniff";
        h["Referrer-Policy"] = "no-referrer";
        h.XFrameOptions = "DENY";
        // The API never answers with a page; if a browser opens a file of it directly, nothing in it may run or be embedded.
        h.ContentSecurityPolicy = "default-src 'none'; frame-ancestors 'none'";
        h["Cross-Origin-Resource-Policy"] = "same-origin";
        // Nothing of the API is kept, except where an endpoint sets its own rule (the help clips, which are not secret and large).
        if (ctx.Request.Path.StartsWithSegments("/api") && Microsoft.Extensions.Primitives.StringValues.IsNullOrEmpty(h.CacheControl)) h.CacheControl = "no-store";
        return Task.CompletedTask;
    });
    await next();
});
app.UseAuthentication();
app.UseRateLimiter();
app.UseAuthorization();

app.MapGet("/healthz", () => Results.Ok("ok")).AllowAnonymous();

var api = app.MapGroup("/api").AddEndpointFilter(ApiErrors.CheckYear);
api.MapMemberLifecycle();
api.MapApplicationIntake().MapAdmission().MapOnboarding().MapTakeover().MapArchive();
api.MapGovernance();
api.MapAssemblyInvitations();
api.MapPrivacy();
api.MapCircularMails();
api.MapTasks();
Vereinsmeier.Api.Help.HelpVideoEndpoints.MapHelpVideos(api);
api.MapRecognition();

// Members
var members = api.MapGroup("/members").RequireAuthorization(Policies.Praesidium);
members.MapGet("/", async (VereinsDb db, MemberStatus? status, CancellationToken ct) =>
    (await db.Members.Where(m => status == null || m.Status == status)
        .OrderBy(m => m.Number).ThenBy(m => m.LastName).ToListAsync(ct)).Select(MemberDto.From));
members.MapGet("/{id:guid}", async (Guid id, VereinsDb db, CancellationToken ct) =>
    await db.Members.FindAsync([id], ct) is { } m ? Results.Ok(MemberDto.From(m)) : Results.NotFound());
members.MapPost("/{id:guid}/admit", async (Guid id, AdmitInput input, MemberService s, CancellationToken ct) =>
    MemberDto.From(await s.AdmitAsync(id, input.ResolutionId, input.Type, ct)));
members.MapPost("/{id:guid}/reject", async (Guid id, ResolutionRef input, MemberService s, CancellationToken ct) =>
    MemberDto.From(await s.RejectAsync(id, input.ResolutionId, ct)));
members.MapPost("/{id:guid}/exit", async (Guid id, ExitInput input, MemberService s, CancellationToken ct) =>
    MemberDto.From(await s.ExitAsync(id, input.Reason, input.Date, input.ResolutionId, ct, input.Ground)));

// Resolutions
var resolutions = api.MapGroup("/resolutions").RequireAuthorization(Policies.Praesidium);
// Taken-over resolutions are listed only for the places where an old decision is the real source (?historic=true).
resolutions.MapGet("/", async (VereinsDb db, bool? historic, CancellationToken ct) =>
    (await db.Resolutions.Where(r => historic == true || !r.Historic).OrderByDescending(r => r.Date).ThenByDescending(r => r.Number).ToListAsync(ct)).Select(ResolutionDto.From));
resolutions.MapPost("/", async (DirectResolutionInput input, DirectResolutionService s, CancellationToken ct) =>
    ResolutionDto.From(await s.RecordAsync(input, ct)));

// Meetings
var meetings = api.MapGroup("/meetings").RequireAuthorization(Policies.Praesidium);
meetings.MapGet("/", async (VereinsDb db, GovernanceService s, CancellationToken ct) =>
{
    var list = await db.Meetings.AsNoTracking().OrderByDescending(m => m.StartsAt).ToListAsync(ct);
    foreach (var m in list) await s.WithInvitedCountAsync(m, ct);
    return list;
});
meetings.MapPost("/", async (MeetingInput input, GovernanceService s, CancellationToken ct) => await s.CreateAsync(input, ct));
meetings.MapGet("/{id:guid}/invitation-preview", async (Guid id, VereinsDb db, GovernanceService s, CancellationToken ct) =>
    await db.Meetings.FindAsync([id], ct) is { } m
        ? Results.Ok(new { text = s.InvitationText(m, await MeetingAgenda.LinesAsync(db, m, ct)), invitees = (await s.InviteesAsync(m, ct)).Count })
        : Results.NotFound());
meetings.MapPost("/{id:guid}/invite", async (Guid id, GovernanceService s, CancellationToken ct) => await s.InviteAsync(id, ct));
meetings.MapPut("/{id:guid}/attendance", async (Guid id, List<Guid> present, GovernanceService s, CancellationToken ct) => await s.SetAttendanceAsync(id, present, ct));
meetings.MapPost("/{id:guid}/resolutions", async (Guid id, MeetingResolutionInput input, GovernanceService s, ResolutionService r, CancellationToken ct) =>
    ResolutionDto.From(await s.ResolveAsync(id, input, r, ct)));
meetings.MapPost("/{id:guid}/motions", async (Guid id, MotionInput input, GovernanceService s, CancellationToken ct) =>
    await s.SubmitMotionAsync(id, input.MemberId, input.Title, input.Text, ct));
meetings.MapGet("/{id:guid}/motions", async (Guid id, VereinsDb db, CancellationToken ct) =>
    await db.Motions.Where(m => m.MeetingId == id).OrderBy(m => m.SubmittedAt).ToListAsync(ct));
meetings.MapPost("/{id:guid}/close", async (Guid id, CloseMeetingInput input, GovernanceService s, CancellationToken ct) => await s.CloseAsync(id, input.Minutes, ct));

// Fees
var fees = api.MapGroup("/fees").RequireAuthorization(Policies.Finance);
fees.MapGet("/runs/{year:int}/preview", (int year, DateOnly dueDate, FeeService s, CancellationToken ct) => s.PreviewAsync(year, dueDate, ct));
fees.MapPost("/runs/{year:int}", async (int year, FeeRunInput input, FeeService s, CancellationToken ct) =>
    new { created = (await s.CreateRunAsync(year, input.DueDate, ct)).Count, warnings = (await s.NoticesAsync(ct, year)).Warnings });
fees.MapGet("/runs/notices", (FeeService s, int? year, CancellationToken ct) => s.NoticesAsync(ct, year));
fees.MapPost("/runs/{year:int}/notify", async (int year, FeeNotifier n, CancellationToken ct) => await n.SendNoticesAsync(year, ct));
fees.MapGet("/claims/{id:guid}/notice.pdf", async (Guid id, VereinsDb db, IOptions<ClubOptions> club, TimeProvider clock, CancellationToken ct) =>
{
    var c = await db.FeeClaims.FindAsync([id], ct);
    var m = c is null ? null : await db.Members.FindAsync([c.MemberId], ct);
    if (c is null || m is null) return Results.NotFound();
    var pdf = Vereinsmeier.Api.Documents.FeeNoticePdf.Render(club.Value, m, c, ClubTime.Today(clock), null);
    return Results.File(pdf, "application/pdf", $"Beitrag-{c.Year}-{c.Reference}.pdf");
});
fees.MapGet("/claims", async (VereinsDb db, int? year, CancellationToken ct) =>
    await db.FeeClaims.Where(c => year == null || c.Year == year).OrderBy(c => c.Reference).ToListAsync(ct));
fees.MapGet("/claims/{id:guid}/qr.png", async (Guid id, VereinsDb db, IOptions<ClubOptions> club, CancellationToken ct) =>
{
    var c = await db.FeeClaims.FindAsync([id], ct);
    if (c is null) return Results.NotFound();
    if (c.Outstanding <= 0) return Results.UnprocessableEntity(new { error = "Der Beitrag ist bereits bezahlt." });
    var payload = EpcQr.Payload(club.Value.Name, club.Value.Iban, club.Value.Bic, c.Outstanding, $"Mitgliedsbeitrag {c.Year} {c.Reference}");
    return Results.File(EpcQr.Png(payload), "image/png");
});
fees.MapPost("/bank-import/camt053", async (IFormFile file, SimilarLines? similar, FeeService s, YearEndService y, CancellationToken ct) =>
{
    using var stream = new MemoryStream();
    await file.CopyToAsync(stream, ct);
    stream.Position = 0;
    var result = await s.ImportAsync(Camt053.Parse(stream), similar, ct);
    if (result.Similar.Count > 0) return result;
    stream.Position = 0;
    await y.RecordStatementBalancesAsync(Camt053.ParseClosingBalances(stream), ct);
    return result;
}).DisableAntiforgery().WithMetadata(RequestLimits.File(Camt053.MaxBytes));
fees.MapGet("/bank-transactions/unmatched", (FeeService s, CancellationToken ct) => s.WaitingAsync(ct));
fees.MapPost("/bank-transactions/{id:guid}/assign", async (Guid id, AssignInput input, FeeService s, CancellationToken ct) =>
    new { note = await s.AssignAsync(id, input.ClaimId, input.Overpaid, ct) });
api.MapPaymentEndpoints().MapPaymentCorrections().MapFeePeople();

// Receipts
var receipts = api.MapGroup("/receipts").RequireAuthorization(Policies.Finance);
receipts.MapGet("/", async (VereinsDb db, ReceiptStatus? status, CancellationToken ct) =>
    await db.Receipts.Where(r => status == null || r.Status == status).OrderByDescending(r => r.ReceivedAt).ToListAsync(ct));
// A suggestion only: nothing is booked or confirmed by it.
receipts.MapGet("/category-suggestion", (string? supplier, VereinsDb db, CancellationToken ct) => CategorySuggestions.SuggestAsync(db, supplier, ct));
// Address only, never the password. The login of the mailbox is the address when it contains an "@".
receipts.MapGet("/mailbox", (IOptions<MailOptions> o) =>
    Results.Ok(new { address = o.Value.ReceiptImapHost != "" && o.Value.ReceiptImapUser.Contains('@') ? o.Value.ReceiptImapUser : null }));
receipts.MapPost("/", async (IFormFile file, string? note, ReceiptService s, ICurrentActor actor, CancellationToken ct) =>
{
    using var ms = new MemoryStream();
    await file.CopyToAsync(ms, ct);
    var r = await s.IngestAsync(new IncomingFile(file.FileName, file.ContentType, ms.ToArray()), ReceiptSource.Upload, actor.Name, note, ct);
    return r.Rejected is not null ? Results.UnprocessableEntity(new { error = r.Rejected }) : Results.Ok(new { r.Receipt, r.Duplicate });
}).DisableAntiforgery().WithMetadata(RequestLimits.File(ReceiptService.MaxSize));
receipts.MapGet("/{id:guid}/file", async (Guid id, VereinsDb db, IFileStore store, CancellationToken ct) =>
    await ReceiptFiles.ServeAsync(await db.Receipts.FindAsync([id], ct), store, ct));
receipts.MapPost("/{id:guid}/confirm", async (Guid id, ConfirmInput input, ReceiptService s, CancellationToken ct) => await s.ConfirmAsync(id, input, ct));
receipts.MapPost("/{id:guid}/reject", async (Guid id, ReceiptService s, CancellationToken ct) => await s.RejectAsync(id, ct));

// Cash book
var cash = api.MapGroup("/cash").RequireAuthorization(Policies.Finance);
var cashRead = api.MapGroup("/cash").RequireAuthorization(Policies.FinanceRead);
cashRead.MapGet("/accounts", async (HttpContext http, VereinsDb db, CancellationToken ct) =>
{
    var max = AuditorAuthorization.MaxYear(http);
    return await db.CashAccounts.Where(a => max == null || a.OpeningDate.Year <= max).OrderBy(a => a.Name).ToListAsync(ct);
}).FiscalYear(FiscalYearFrom.AnyTerm);
cash.MapPost("/accounts", async (CashAccount input, CashService s, CancellationToken ct) => await s.AddAccountAsync(input, ct));
cash.MapPost("/accounts/{id:guid}/main-bank", (Guid id, CashService s, CancellationToken ct) => s.SetMainBankAsync(id, ct));
cashRead.MapGet("/entries", async (VereinsDb db, int year, CancellationToken ct) =>
    await db.CashEntries.Where(e => e.Date.Year == year).OrderBy(e => e.Date).ToListAsync(ct)).FiscalYear(FiscalYearFrom.Query);
cash.MapPost("/entries", async (EntryInput input, ReceiptLinkService s, CancellationToken ct) => await s.AddEntryAsync(input, ct));
cash.MapPost("/entries/{id:guid}/categorize", async (Guid id, CategorizeInput input, ReceiptLinkService s, CancellationToken ct) =>
    await s.CategorizeAsync(id, input.Category, input.ReceiptId, ct));
cashRead.MapGet("/years/{year:int}/report", async (int year, CashService s, CancellationToken ct) => await s.ReportAsync(year, ct));
cashRead.MapGet("/years/{year:int}/export.csv", async (int year, CashService s, CancellationToken ct) =>
    Results.File(await s.ExportCsvAsync(year, ct), "text/csv; charset=utf-8", $"kassabuch-{year}.csv"));
cash.MapPost("/years/{year:int}/close", async (int year, CashService s, CancellationToken ct) => await s.CloseAsync(year, ct))
    .RequireAuthorization(Policies.Praesidium);
api.MapCashAudit().MapAuditors().MapOffices().MapHandover();
api.MapReceiptLinks().MapExpenseApprovals().MapEntryVoids();

// Inventory
var inventory = api.MapGroup("/inventory").RequireAuthorization(Policies.Praesidium);
inventory.MapGet("/", async (VereinsDb db, CancellationToken ct) => await db.InventoryItems.OrderBy(i => i.Number).ToListAsync(ct));
inventory.MapPost("/", async (ItemInput input, InventoryService s, CancellationToken ct) => await s.AddAsync(input, ct));
inventory.MapGet("/{id:guid}", async (Guid id, VereinsDb db, CancellationToken ct) =>
    await db.InventoryItems.FindAsync([id], ct) is { } item
        ? Results.Ok(new
        {
            item,
            loans = await db.Loans.Where(l => l.ItemId == id).OrderByDescending(l => l.LentOn).ToListAsync(ct),
            maintenance = await db.MaintenanceRecords.Where(r => r.ItemId == id).OrderByDescending(r => r.Date).ToListAsync(ct),
        })
        : Results.NotFound());
inventory.MapPost("/{id:guid}/lend", async (Guid id, LoanInput input, InventoryService s, CancellationToken ct) => await s.LendAsync(id, input, ct));
inventory.MapPost("/{id:guid}/return", async (Guid id, ReturnInput input, InventoryService s, CancellationToken ct) => await s.ReturnAsync(id, input, ct));
inventory.MapPost("/{id:guid}/maintenance", async (Guid id, MaintenanceInput input, InventoryService s, CancellationToken ct) =>
    await s.RecordMaintenanceAsync(id, input, ct));
inventory.MapGet("/{id:guid}/label.png", async (Guid id, VereinsDb db, IConfiguration cfg, CancellationToken ct) =>
    await db.InventoryItems.FindAsync([id], ct) is { } item
        ? Results.File(InventoryService.LabelQr(cfg["PublicUrl"] ?? "http://localhost:5173", item), "image/png")
        : Results.NotFound());
inventory.MapInventoryPhotos();
api.MapInventoryEditing();
inventory.MapGet("/overdue", async (InventoryService s, CancellationToken ct) => await s.OverdueAsync(ct));
inventory.MapGet("/checks-due", async (InventoryService s, int? days, CancellationToken ct) => await s.ChecksDueAsync(days ?? 30, ct));

// Self-service, account links, retention (UC-M-06, UC-M-07)
api.MapSelfService();
api.MapSettings();

// Audit
api.MapGet("/audit/verify", async (VereinsDb db, IConfiguration cfg, System.Security.Claims.ClaimsPrincipal user, CancellationToken ct) => new
{
    firstBroken = await AuditChain.FirstBrokenAsync(db, ct),
    // Only for the Präsidium: whether the app's own database account is limited to adding entries.
    appendOnly = user.IsInRole(Roles.Praesident) || user.IsInRole(Roles.Vizepraesident)
        ? (await DatabaseAccounts.ProblemsAsync(db, cfg, ct)).Count == 0 : (bool?)null,
}).RequireAuthorization(Policies.FinanceRead).FiscalYear(FiscalYearFrom.AnyTerm);

// VM_ROLE=migrate applies database migrations, sets the rights of the app account and exits (Kubernetes init container / job).
// If that does not work the process ends with 1 and one log line, never with an unhandled exception.
if (role == "migrate" || app.Configuration.GetValue<bool>("Db:MigrateOnStart"))
{
    try
    {
        using var scope = app.Services.CreateScope();
        await DatabaseAccounts.MigrateAsync(scope.ServiceProvider.GetRequiredService<VereinsDb>(), app.Configuration, app.Logger);
    }
    catch (Exception e)
    {
        app.Logger.LogCritical("The database could not be migrated, the process ends: {Reason}", e is DatabaseUnavailableException or InvalidOperationException ? e.Message : $"{e.GetType().Name}: {e.Message}");
        await app.DisposeAsync(); // flushes the log
        return 1;
    }
    if (role == "migrate") return 0;
}

app.Run();
return 0;

public sealed record AdmitInput(Guid ResolutionId, MemberType Type);
public sealed record ResolutionRef(Guid ResolutionId);
/// <param name="Ground">Why the club ends the membership; mandatory for arrears and expulsion.</param>
public sealed record ExitInput(ExitReason Reason, DateOnly Date, Guid? ResolutionId, string? Ground = null);
public sealed record FeeRunInput(DateOnly DueDate);
public sealed record AssignInput(Guid ClaimId, bool Overpaid = false);
public sealed record MotionInput(Guid? MemberId, string Title, string Text);
public sealed record CloseMeetingInput(string Minutes);
public sealed record CategorizeInput(string Category, Guid? ReceiptId);

public sealed record MemberDto(Guid Id, int? Number, string FirstName, string LastName, string Email, string? CallSign,
    string Type, string Status, string FeeCategory, DateOnly? AppliedOn, DateOnly? EntryDate, DateOnly? ExitDate,
    DateTimeOffset? TakenOverAt = null, string? TakenOverBy = null)
{
    public static MemberDto From(Member m) => new(m.Id, m.Number, m.FirstName, m.LastName, m.Email, m.CallSign,
        m.Type.ToString(), m.Status.ToString(), m.FeeCategory, m.AppliedOn, m.EntryDate, m.ExitDate, m.TakenOverAt, m.TakenOverBy);
}

public sealed record ResolutionDto(Guid Id, string Label, string Body, DateOnly Date, string Title, int Yes, int No, int Abstain, string Outcome, bool CastingVoteUsed,
    Guid? MeetingId, string Kind, List<Guid> MemberIds)
{
    public static ResolutionDto From(Resolution r) => new(r.Id, r.Label, r.Body.ToString(), r.Date, r.Title, r.Yes, r.No, r.Abstain, r.Outcome.ToString(), r.CastingVoteUsed,
        r.MeetingId, r.Kind.ToString(), r.MemberIds);
}

public partial class Program;
