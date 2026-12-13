using Microsoft.AspNetCore.Mvc;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Recognition;

/// <summary>UC-T-05. Everything is for the Präsidium. Without release nothing is sent, and a picture can always be read by a person alone.</summary>
public static class RecognitionEndpoints
{
    public static IServiceCollection AddRecognition(this IServiceCollection services, IConfiguration configuration, bool runWorker)
    {
        services.Configure<RecognitionOptions>(configuration.GetSection("Recognition"));
        services.AddScoped<RecognitionGate>().AddScoped<RecognitionService>().AddScoped<ClaudeRecognizer>().AddScoped<RecognitionProcessor>();
        if (runWorker) services.AddHostedService<RecognitionWorker>();
        return services;
    }

    public static RouteGroupBuilder MapRecognition(this RouteGroupBuilder api)
    {
        var r = api.MapGroup("/recognition").RequireAuthorization(Policies.Praesidium);
        r.MapGet("/", (RecognitionService s, CancellationToken ct) => s.StatusAsync(ct));
        r.MapPut("/enabled", (RecognitionEnabledInput input, RecognitionService s, CancellationToken ct) => s.SetEnabledAsync(input.Enabled, ct));

        var t = api.MapGroup("/takeover").RequireAuthorization(Policies.Praesidium);
        t.MapGet("/sources/{id:guid}/images", (Guid id, RecognitionService s, CancellationToken ct) => s.ListAsync(id, ct));
        // One picture per request; the browser sends several one after the other. It stays in memory and is made into a new picture at once.
        t.MapPost("/sources/{id:guid}/images", async (Guid id, IFormFile file, RecognitionService s, Microsoft.Extensions.Options.IOptions<RecognitionOptions> o, CancellationToken ct) =>
        {
            if (file.Length > o.Value.MaxUploadBytes) throw new DomainException($"Die Datei ist größer als {o.Value.MaxUploadBytes / (1024 * 1024)} MB.");
            using var ms = new MemoryStream();
            await file.CopyToAsync(ms, ct);
            return Results.Created("", await s.UploadAsync(id, ms.ToArray(), ct));
        }).DisableAntiforgery().WithMetadata(RequestLimits.File(10 * 1024 * 1024)).WithFormOptions(memoryBufferThreshold: 10 * 1024 * 1024 + 64 * 1024);
        t.MapGet("/images/{id:guid}/file", async (Guid id, RecognitionService s, CancellationToken ct) =>
            await s.ImageAsync(id, ct) is { } image ? Results.File(image.Bytes, image.ContentType) : Results.NotFound());
        t.MapPost("/images/release", (ReleaseImagesInput input, RecognitionService s, CancellationToken ct) => s.ReleaseAsync(input.Ids, input.Destination, ct));
        t.MapPost("/images/{id:guid}/withdraw", (Guid id, RecognitionService s, CancellationToken ct) => Done(s.WithdrawAsync(id, ct)));
        t.MapPost("/images/{id:guid}/confirm", (Guid id, ConfirmRowsInput input, RecognitionService s, CancellationToken ct) => s.ConfirmAsync(id, input.Rows, ct));
        t.MapDelete("/images/{id:guid}", (Guid id, RecognitionService s, CancellationToken ct) => Done(s.DiscardAsync(id, ct)));
        return api;
    }

    private static async Task<IResult> Done(Task work)
    {
        await work;
        return Results.NoContent();
    }
}
