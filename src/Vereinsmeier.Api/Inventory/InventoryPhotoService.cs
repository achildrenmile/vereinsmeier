using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Inventory;

public sealed record PhotoFile(string FileName, byte[] Content);

/// <summary>
/// Item photo (UC-I-01): one photo per item plus an optional thumbnail, stored via <see cref="IFileStore"/>
/// below <c>inventory/{itemId}/</c>. The content type is taken from the file content, never from the client.
/// Changes are audited through <see cref="InventoryItem"/>.
/// </summary>
public sealed class InventoryPhotoService(VereinsDb db, IFileStore store, TimeProvider clock)
{
    public const long MaxPhotoBytes = 15 * 1024 * 1024;
    public const long MaxThumbnailBytes = 512 * 1024;

    public async Task<InventoryItem> SetAsync(Guid itemId, PhotoFile photo, PhotoFile? thumbnail, CancellationToken ct = default)
    {
        var item = await db.InventoryItems.FindAsync([itemId], ct) ?? throw new DomainException("Gegenstand nicht gefunden.");
        if (photo.Content.Length == 0 || photo.Content.Length > MaxPhotoBytes)
            throw new DomainException("Foto leer oder größer als 15 MB.");
        var type = Sniff(photo.Content) ?? throw new DomainException("Nur JPEG, PNG, HEIC oder WebP als Foto.");
        string? thumbType = null;
        if (thumbnail is not null)
        {
            thumbType = Sniff(thumbnail.Content);
            if (thumbType is null or "image/heic" || thumbnail.Content.Length > MaxThumbnailBytes)
                throw new DomainException("Vorschaubild ungültig.");
        }

        var oldKeys = new[] { item.PhotoKey, item.ThumbnailKey };
        var stamp = Guid.NewGuid().ToString("N");
        var photoKey = $"inventory/{item.Id}/{stamp}{Extension(type)}";
        await store.SaveAsync(photoKey, new MemoryStream(photo.Content), ct);
        string? thumbKey = null;
        if (thumbnail is not null)
        {
            thumbKey = $"inventory/{item.Id}/{stamp}-thumb{Extension(thumbType!)}";
            await store.SaveAsync(thumbKey, new MemoryStream(thumbnail.Content), ct);
        }

        item.PhotoKey = photoKey;
        item.PhotoContentType = type;
        item.ThumbnailKey = thumbKey;
        item.PhotoUpdatedAt = clock.GetUtcNow();
        await db.SaveChangesAsync(ct);

        foreach (var key in oldKeys.OfType<string>()) await store.DeleteAsync(key, ct);
        return item;
    }

    public async Task DeleteAsync(Guid itemId, CancellationToken ct = default)
    {
        var item = await db.InventoryItems.FindAsync([itemId], ct) ?? throw new DomainException("Gegenstand nicht gefunden.");
        if (item.PhotoKey is null) return;
        var oldKeys = new[] { item.PhotoKey, item.ThumbnailKey };
        item.PhotoKey = null;
        item.PhotoContentType = null;
        item.ThumbnailKey = null;
        item.PhotoUpdatedAt = clock.GetUtcNow();
        await db.SaveChangesAsync(ct);
        foreach (var key in oldKeys.OfType<string>()) await store.DeleteAsync(key, ct);
    }

    /// <summary>Opens the photo or its thumbnail; null if there is none.</summary>
    public async Task<(Stream Content, string ContentType)?> OpenAsync(Guid itemId, bool thumbnail, CancellationToken ct = default)
    {
        var item = await db.InventoryItems.FindAsync([itemId], ct);
        var key = thumbnail ? item?.ThumbnailKey : item?.PhotoKey;
        if (key is null || await store.OpenAsync(key, ct) is not { } stream) return null;
        var type = thumbnail ? ContentTypeFor(key) : item!.PhotoContentType ?? ContentTypeFor(key);
        return (stream, type);
    }

    /// <summary>Detects JPEG, PNG, WebP and HEIC/HEIF by their magic bytes.</summary>
    public static string? Sniff(ReadOnlySpan<byte> b)
    {
        if (b.Length >= 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF) return "image/jpeg";
        if (b.Length >= 8 && b[..8].SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A })) return "image/png";
        if (b.Length >= 12 && b[..4].SequenceEqual("RIFF"u8) && b[8..12].SequenceEqual("WEBP"u8)) return "image/webp";
        if (b.Length >= 12 && b[4..8].SequenceEqual("ftyp"u8))
        {
            var brand = System.Text.Encoding.ASCII.GetString(b[8..12]);
            if (brand is "heic" or "heix" or "hevc" or "hevx" or "heim" or "heis" or "mif1" or "msf1") return "image/heic";
        }
        return null;
    }

    private static string Extension(string type) => type switch
    {
        "image/jpeg" => ".jpg",
        "image/png" => ".png",
        "image/webp" => ".webp",
        _ => ".heic",
    };

    private static string ContentTypeFor(string key) => Path.GetExtension(key) switch
    {
        ".jpg" => "image/jpeg",
        ".png" => "image/png",
        ".webp" => "image/webp",
        _ => "image/heic",
    };
}
