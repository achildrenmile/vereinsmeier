using System.Security.Cryptography;
using SkiaSharp;
using Vereinsmeier.Api.Inventory;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Receipts;

namespace Vereinsmeier.Api.Recognition;

public sealed record PreparedImage(byte[] Bytes, int Width, int Height, string Sha256);

/// <summary>
/// Makes the picture that is shown, stored and, if released, sent: decoded and written again as a JPEG, so that no metadata
/// survives (camera, time, GPS position, thumbnails, comments), turned upright, scaled down and without transparency.
/// Pictures are accepted by their content, not by name or claimed type. A PDF gives its first page, if that is a scan.
/// </summary>
public static class ImagePreparation
{
    public static async Task<PreparedImage> PrepareAsync(byte[] file, RecognitionOptions o, CancellationToken ct)
    {
        if (file.Length is 0 || file.Length > o.MaxUploadBytes) throw new DomainException($"Die Datei ist leer oder größer als {o.MaxUploadBytes / (1024 * 1024)} MB.");
        var type = ReceiptFiles.Type(file);
        if (type == "application/pdf")
        {
            // Only the first page, and only if it is a scanned picture; the text layer of a PDF is not an image.
            byte[]? image;
            try { (_, image) = await PdfContent.ReadAsync(file, o.MaxSourcePixels, ct); }
            catch (Exception ex) when (ex is InvalidDataException or IOException or TimeoutException) { image = null; }
            if (image is null || InventoryPhotoService.Sniff(image) is not ("image/jpeg" or "image/png"))
                throw new DomainException("Aus dieser PDF-Datei kann kein Bild der ersten Seite gelesen werden. Bitte lade ein Foto oder einen Scan als JPEG oder PNG hoch.");
            file = image;
            type = InventoryPhotoService.Sniff(file);
        }
        if (type is not ("image/jpeg" or "image/png")) throw new DomainException("Bitte lade ein Foto oder einen Scan als JPEG oder PNG hoch (oder eine PDF-Datei mit einem Scan).");
        var size = ImageSize.Pixels(file);
        if (size is null or 0) throw new DomainException("Die Größe des Bildes ist nicht lesbar.");
        if (size > o.MaxSourcePixels) throw new DomainException(TooLarge(o));
        return await ImageContent.RenderAsync(file, o, ct);
    }

    /// <summary>Decodes and writes the picture again. Runs only in the helper process of <see cref="ImageContent"/>, never in the API process.</summary>
    internal static PreparedImage Render(byte[] file, RecognitionOptions o)
    {
        using var codec = SKCodec.Create(new SKMemoryStream(file)) ?? throw new DomainException("Das Bild konnte nicht gelesen werden.");
        if ((long)codec.Info.Width * codec.Info.Height > o.MaxSourcePixels) throw new DomainException(TooLarge(o));
        var origin = codec.EncodedOrigin;
        // Only a complete picture: a cut-off file would give a half grey sheet that looks like a result.
        using var decoded = new SKBitmap(new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        if (codec.GetPixels(decoded.Info, decoded.GetPixels()) != SKCodecResult.Success) throw new DomainException("Das Bild ist beschädigt oder unvollständig.");
        var (w, h) = origin is >= SKEncodedOrigin.LeftTop ? (decoded.Height, decoded.Width) : (decoded.Width, decoded.Height);
        var scale = Math.Min(1.0, (double)o.MaxImageEdge / Math.Max(w, h));
        var (tw, th) = (Math.Max(1, (int)Math.Round(w * scale)), Math.Max(1, (int)Math.Round(h * scale)));

        using var surface = SKSurface.Create(new SKImageInfo(tw, th, SKColorType.Rgba8888, SKAlphaType.Opaque));
        var canvas = surface.Canvas;
        canvas.Clear(SKColors.White);
        canvas.Scale((float)scale);
        canvas.Concat(Upright(origin, decoded.Width, decoded.Height));
        using var image = SKImage.FromBitmap(decoded);
        using var paint = new SKPaint { IsAntialias = true };
        canvas.DrawImage(image, 0, 0, new SKSamplingOptions(SKCubicResampler.Mitchell), paint);
        using var result = surface.Snapshot();
        using var data = result.Encode(SKEncodedImageFormat.Jpeg, Math.Clamp(o.JpegQuality, 40, 95)) ?? throw new DomainException("Das Bild konnte nicht umgewandelt werden.");
        var bytes = data.ToArray();
        return new(bytes, tw, th, Convert.ToHexStringLower(SHA256.HashData(bytes)));
    }

    internal static string TooLarge(RecognitionOptions o) =>
        $"Das Bild ist zu groß (höchstens {o.MaxSourcePixels / 1_000_000} Megapixel, das reicht für ein Handyfoto). Bitte verkleinere es oder fotografiere es mit niedrigerer Auflösung.";

    /// <summary>Matrix that turns a picture stored with the EXIF orientation <paramref name="origin"/> upright (w and h are the stored size).</summary>
    private static SKMatrix Upright(SKEncodedOrigin origin, int w, int h) => origin switch
    {
        SKEncodedOrigin.TopRight => new SKMatrix(-1, 0, w, 0, 1, 0, 0, 0, 1),
        SKEncodedOrigin.BottomRight => new SKMatrix(-1, 0, w, 0, -1, h, 0, 0, 1),
        SKEncodedOrigin.BottomLeft => new SKMatrix(1, 0, 0, 0, -1, h, 0, 0, 1),
        SKEncodedOrigin.LeftTop => new SKMatrix(0, 1, 0, 1, 0, 0, 0, 0, 1),
        SKEncodedOrigin.RightTop => new SKMatrix(0, -1, h, 1, 0, 0, 0, 0, 1),
        SKEncodedOrigin.RightBottom => new SKMatrix(0, -1, h, -1, 0, w, 0, 0, 1),
        SKEncodedOrigin.LeftBottom => new SKMatrix(0, 1, 0, -1, 0, w, 0, 0, 1),
        _ => SKMatrix.Identity,
    };
}
