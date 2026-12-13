using System.Buffers.Binary;
using System.Text;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Recognition;

namespace Vereinsmeier.Tests;

/// <summary>What is made of an upload before it is shown, stored or sent (UC-T-05): no metadata, upright, small, opaque, and only pictures.</summary>
public class ImagePreparationTests
{
    private static readonly RecognitionOptions Options = new();

    private static Task<PreparedImage> PrepareAsync(byte[] file, RecognitionOptions? o = null) => ImagePreparation.PrepareAsync(file, o ?? Options, CancellationToken.None);

    [Fact]
    public async Task Metadata_comments_and_thumbnails_do_not_survive()
    {
        var original = Pictures.WithExif(Pictures.Jpeg(1200, 900, 3), 1, "GPS-48.2082N-16.3738E-Canon-IMG1234");
        Assert.Contains("GPS-48.2082N", Encoding.Latin1.GetString(original));
        var prepared = await PrepareAsync(original);
        var text = Encoding.Latin1.GetString(prepared.Bytes);
        Assert.DoesNotContain("GPS-", text);
        Assert.DoesNotContain("COMMENT-", text);
        Assert.DoesNotContain("Exif", text);
        Assert.DoesNotContain("Canon", text);
        Assert.Equal(new byte[] { 0xFF, 0xD8, 0xFF }, prepared.Bytes[..3]);
    }

    [Fact]
    public async Task A_phone_photo_is_turned_upright_and_scaled_down()
    {
        // Orientation 6: the picture is stored lying down (4000 x 3000) and has to be turned to 3000 x 4000, then scaled to 1568 on the long edge.
        var prepared = await PrepareAsync(Pictures.WithExif(Pictures.Jpeg(2000, 1500, 1), 6, "x"));
        Assert.Equal((1176, 1568), (prepared.Width, prepared.Height));
        Assert.Equal((1176, 1568), Pictures.Size(prepared.Bytes));
    }

    [Fact]
    public async Task A_small_picture_is_not_enlarged_and_a_transparent_one_becomes_opaque()
    {
        var prepared = await PrepareAsync(Pictures.Png(300, 200, 2, alpha: true));
        Assert.Equal((300, 200), (prepared.Width, prepared.Height));
        using var codec = SkiaSharp.SKCodec.Create(new SkiaSharp.SKMemoryStream(prepared.Bytes))!;
        Assert.Equal(SkiaSharp.SKEncodedImageFormat.Jpeg, codec.EncodedFormat);
        using var bmp = SkiaSharp.SKBitmap.Decode(prepared.Bytes);
        Assert.Equal(SkiaSharp.SKColors.White, bmp.GetPixel(250, 5).WithAlpha(255) is var px && px.Red > 240 && px.Green > 240 && px.Blue > 240 ? SkiaSharp.SKColors.White : px);
    }

    [Fact]
    public async Task The_same_content_gives_the_same_hash_and_another_content_another()
    {
        var a = await PrepareAsync(Pictures.Jpeg(500, 400, 1));
        Assert.Equal(a.Sha256, (await PrepareAsync(Pictures.Jpeg(500, 400, 1))).Sha256);
        Assert.NotEqual(a.Sha256, (await PrepareAsync(Pictures.Jpeg(500, 400, 2))).Sha256);
        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(a.Bytes)), a.Sha256);
    }

    [Theory]
    [InlineData("<html><script>alert(1)</script></html>")]
    [InlineData("%PDF-1.4 nothing in here")]
    [InlineData("GIF89a....")]
    [InlineData("")]
    public async Task Only_pictures_are_accepted_whatever_the_name_says(string content) =>
        await Assert.ThrowsAsync<DomainException>(() => PrepareAsync(Encoding.UTF8.GetBytes(content)));

    [Fact]
    public async Task A_truncated_or_enormous_picture_is_refused_before_it_is_decoded()
    {
        var jpeg = Pictures.Jpeg(800, 600, 1);
        await Assert.ThrowsAsync<DomainException>(() => PrepareAsync(jpeg[..(jpeg.Length / 3)]));
        // A header of 60000 x 60000 pixels in a few bytes.
        var header = new byte[33];
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13 }.CopyTo(header, 0);
        "IHDR"u8.CopyTo(header.AsSpan(12));
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(16), 60000);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(20), 60000);
        header[24] = 8; header[25] = 2;
        var error = await Assert.ThrowsAsync<DomainException>(() => PrepareAsync(header));
        Assert.Contains("zu groß", error.Message);
        await Assert.ThrowsAsync<DomainException>(() => PrepareAsync(new byte[Options.MaxUploadBytes + 1]));
    }
}
