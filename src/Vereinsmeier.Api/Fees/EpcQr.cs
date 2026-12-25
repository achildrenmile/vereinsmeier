using System.Text;
using QRCoder;

namespace Vereinsmeier.Api.Fees;

/// <summary>EPC QR code ("GiroCode", "Zahlschein-QR") per EPC069-12, version 002, SEPA credit transfer.</summary>
public static class EpcQr
{
    /// <summary>Builds the EPC069-12 payload. The beneficiary name is shortened to the EPC069-12 maximum of 70 characters.</summary>
    public static string Payload(string beneficiary, string iban, string? bic, decimal amount, string remittance)
    {
        if (string.IsNullOrWhiteSpace(beneficiary))
            throw new ArgumentException("Beneficiary name is required.", nameof(beneficiary));
        if (beneficiary.Length > 70)
            beneficiary = beneficiary[..70];
        var cleanIban = iban.Replace(" ", "").ToUpperInvariant();
        if (!Iban.IsValid(cleanIban))
            throw new ArgumentException("Invalid IBAN.", nameof(iban));
        if (amount is < 0.01m or > 999_999_999.99m)
            throw new ArgumentOutOfRangeException(nameof(amount));
        if (remittance.Length > 140)
            throw new ArgumentException("Remittance text is at most 140 characters.", nameof(remittance));

        var lines = new[]
        {
            "BCD", "002", "1", "SCT",
            bic?.Replace(" ", "").ToUpperInvariant() ?? "",
            beneficiary,
            cleanIban,
            "EUR" + amount.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture),
            "",          // purpose code
            "",          // structured creditor reference (ISO 11649) – not used
            remittance,  // unstructured remittance information
        };
        var payload = string.Join('\n', lines);
        if (Encoding.UTF8.GetByteCount(payload) > 331)
            throw new InvalidOperationException("EPC payload exceeds 331 bytes.");
        return payload;
    }

    /// <summary>BMP for PDF embedding: PDFsharp's core importer rejects QRCoder's indexed PNGs.</summary>
    public static byte[] Bmp(string payload, int pixelsPerModule = 8)
    {
        using var gen = new QRCodeGenerator();
        using var data = gen.CreateQrCode(payload, QRCodeGenerator.ECCLevel.M, forceUtf8: true);
        return new BitmapByteQRCode(data).GetGraphic(pixelsPerModule);
    }

    public static byte[] Png(string payload, int pixelsPerModule = 6)
    {
        using var gen = new QRCodeGenerator();
        using var data = gen.CreateQrCode(payload, QRCodeGenerator.ECCLevel.M, forceUtf8: true);
        return new PngByteQRCode(data).GetGraphic(pixelsPerModule);
    }
}

public static class Iban
{
    /// <summary>ISO 13616 check (mod 97).</summary>
    public static bool IsValid(string iban)
    {
        iban = iban.Replace(" ", "").ToUpperInvariant();
        if (iban.Length is < 15 or > 34 || !iban.All(char.IsAsciiLetterOrDigit)) return false;
        var rearranged = iban[4..] + iban[..4];
        var remainder = 0;
        foreach (var ch in rearranged)
        {
            var value = char.IsAsciiDigit(ch) ? ch - '0' : ch - 'A' + 10;
            remainder = value > 9 ? (remainder * 100 + value) % 97 : (remainder * 10 + value) % 97;
        }
        return remainder == 1;
    }
}
