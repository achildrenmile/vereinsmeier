using System.Text;
using Vereinsmeier.Api.Inventory;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Receipts;

/// <summary>Type and name of receipt files. Both come from the content, never from the mail or the browser.</summary>
public static class ReceiptFiles
{
    private const int HeadBytes = 1024;
    private const string Unknown = "application/octet-stream";

    /// <summary>Detects JPEG, PNG, HEIC and PDF; null for everything else.</summary>
    public static string? Type(ReadOnlySpan<byte> content) =>
        InventoryPhotoService.Sniff(content) is { } image and not "image/webp" ? image
        // Some programs write a few bytes before the PDF header; readers accept it within the first 1024 bytes.
        : content[..Math.Min(content.Length, HeadBytes)].IndexOf("%PDF-"u8) >= 0 ? "application/pdf"
        : null;

    public static string Extension(string? type) => type switch
    {
        "image/jpeg" => ".jpg",
        "image/png" => ".png",
        "image/heic" => ".heic",
        "application/pdf" => ".pdf",
        _ => ".bin",
    };

    /// <summary>File name without path and control characters, with an extension that fits the type.</summary>
    public static string Name(string? name, string? type)
    {
        var clean = Line(name, int.MaxValue) ?? "";
        clean = clean[(clean.LastIndexOfAny(['/', '\\']) + 1)..].Trim(' ', '.');
        if (clean.Length == 0) clean = "beleg";
        var current = Path.GetExtension(clean).ToLowerInvariant();
        var fits = (type, current) is ("image/jpeg", ".jpg" or ".jpeg") or ("image/png", ".png") or ("image/heic", ".heic" or ".heif") or ("application/pdf", ".pdf");
        var ext = fits ? clean[^current.Length..] : Extension(type);
        var stem = fits ? clean[..^current.Length] : clean;
        return (stem.Length > 120 ? stem[..120].TrimEnd() : stem) + ext;
    }

    /// <summary>One line of text without control characters, or null; subjects and file names are written by strangers.</summary>
    public static string? Line(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var sb = new StringBuilder(text.Length);
        foreach (var c in text) sb.Append(char.IsControl(c) ? ' ' : c);
        var line = sb.ToString().Trim();
        return line.Length == 0 ? null : line.Length <= max ? line : line[..max].TrimEnd();
    }

    /// <summary>
    /// The stored file as a download. The type is read from the file again: older entries hold what the sender claimed.
    /// </summary>
    public static async Task<IResult> ServeAsync(Receipt? r, IFileStore store, CancellationToken ct)
    {
        if (r is null || await store.OpenAsync(r.StorageKey, ct) is not { } stream) return Results.NotFound();
        var head = new byte[HeadBytes];
        var read = await stream.ReadAtLeastAsync(head, head.Length, throwOnEndOfStream: false, ct);
        stream.Position = 0;
        var type = Type(head.AsSpan(0, read));
        return Results.File(stream, type ?? Unknown, Name(r.FiledName is null ? r.OriginalFileName : Path.GetFileName(r.FiledName), type));
    }
}
