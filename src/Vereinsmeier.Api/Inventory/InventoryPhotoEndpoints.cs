using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Inventory;

public static class InventoryPhotoEndpoints
{
    /// <summary>Photo upload, download and removal below the inventory group (same authorization).</summary>
    public static RouteGroupBuilder MapInventoryPhotos(this RouteGroupBuilder inventory)
    {
        // multipart/form-data: "file" (photo) and optional "thumbnail" (small preview rendered by the browser).
        inventory.MapPut("/{id:guid}/photo", async (Guid id, HttpRequest request, InventoryPhotoService s, CancellationToken ct) =>
        {
            if (!request.HasFormContentType) throw new DomainException("Foto fehlt.");
            var form = await request.ReadFormAsync(ct);
            var file = form.Files.GetFile("file") ?? throw new DomainException("Foto fehlt.");
            if (file.Length > InventoryPhotoService.MaxPhotoBytes) throw new DomainException("Foto leer oder größer als 15 MB.");
            var thumb = form.Files.GetFile("thumbnail");
            if (thumb is { Length: > InventoryPhotoService.MaxThumbnailBytes }) throw new DomainException("Vorschaubild ungültig.");
            return await s.SetAsync(id, await ReadAsync(file, ct), thumb is null ? null : await ReadAsync(thumb, ct), ct);
        }).DisableAntiforgery().WithMetadata(RequestLimits.File(InventoryPhotoService.MaxPhotoBytes + InventoryPhotoService.MaxThumbnailBytes));

        inventory.MapGet("/{id:guid}/photo", async (Guid id, bool? thumbnail, InventoryPhotoService s, CancellationToken ct) =>
            await s.OpenAsync(id, thumbnail == true, ct) is { } photo
                ? Results.File(photo.Content, photo.ContentType)
                : Results.NotFound());

        inventory.MapDelete("/{id:guid}/photo", async (Guid id, InventoryPhotoService s, CancellationToken ct) =>
        {
            await s.DeleteAsync(id, ct);
            return Results.NoContent();
        });
        return inventory;
    }

    private static async Task<PhotoFile> ReadAsync(IFormFile file, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        await file.CopyToAsync(ms, ct);
        return new PhotoFile(file.FileName, ms.ToArray());
    }
}
