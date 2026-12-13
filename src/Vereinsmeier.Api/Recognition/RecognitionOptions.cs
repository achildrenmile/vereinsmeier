using System.Text.RegularExpressions;

namespace Vereinsmeier.Api.Recognition;

/// <summary>
/// Section "Recognition": deployment settings of the image recognition (UC-T-05). Everything here is a deployment
/// matter, not a club setting; whether the function runs at all is decided by the Präsidium in the app.
/// </summary>
public sealed class RecognitionOptions
{
    public const string DefaultBaseUrl = "https://api.anthropic.com";

    /// <summary>
    /// Secret of the deployment (environment variable Recognition__ApiKey, never a file of the repo). Empty: not set up.
    /// Never written to a log, an error, the audit log or an answer of the API.
    /// </summary>
    public string? ApiKey { get => key; set => key = value?.Trim(); }
    private string? key;
    /// <summary>The server that gets the images. Only a test points it somewhere else.</summary>
    public string BaseUrl { get; set; } = DefaultBaseUrl;
    /// <summary>A Haiku model, without date suffix.</summary>
    public string Model { get; set; } = "claude-haiku-5-5";
    public int TimeoutSeconds { get; set; } = 60;
    /// <summary>Requests per release, the first one included. Each one passes the gate again and counts against the limits.</summary>
    public int MaxAttempts { get; set; } = 2;
    public int RetryDelaySeconds { get; set; } = 3;
    public int MaxOutputTokens { get; set; } = 4096;

    public int DailyImageLimit { get; set; } = 50;
    /// <summary>In US dollars. A request that could exceed it is not sent.</summary>
    public decimal MonthlyCostLimit { get; set; } = 5m;
    /// <summary>Prices in US dollars per million tokens (Haiku 5.5, prompts up to 100,000 tokens); check them against the price list of the provider.</summary>
    public decimal InputPricePerMillion { get; set; } = 0.10m;
    public decimal OutputPricePerMillion { get; set; } = 0.50m;

    /// <summary>Longest edge of the picture that is sent, in pixels.</summary>
    public int MaxImageEdge { get; set; } = 1568;
    public int JpegQuality { get; set; } = 85;
    /// <summary>Pictures above this size are refused before they are decoded (a phone photo has up to about 25 million pixels).</summary>
    public long MaxSourcePixels { get; set; } = 25_000_000;
    public int MaxUploadBytes { get; set; } = 10 * 1024 * 1024;
    public int MaxImagesPerSource { get; set; } = 100;

    /// <summary>
    /// The SDK could add headers of its own from <c>ANTHROPIC_CUSTOM_HEADERS</c>; if that is set the function does not run.
    /// Read from the environment when the options are created; only a test sets it by hand.
    /// </summary>
    public bool CustomHeadersInEnvironment { get; set; } = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ANTHROPIC_CUSTOM_HEADERS"));

    public int PollSeconds { get; set; } = 5;
    public int MaxParallel { get; set; } = 1;

    /// <summary>Set and made of printable ASCII only: a key with a line break or another odd character is not accepted (it would be an invalid header).</summary>
    public bool KeyConfigured => !string.IsNullOrEmpty(ApiKey) && ApiKey.All(c => c is > ' ' and < '\u007f');
}

/// <summary>Where the images go, as shown to the person before they release one.</summary>
public sealed record RecognitionDestination(string Provider, string Host, string Model, string Country, string Fingerprint, bool Valid)
{
    private static readonly Regex ModelName = new("^[a-z0-9][a-z0-9.-]{1,60}$", RegexOptions.Compiled);

    public static RecognitionDestination From(RecognitionOptions o)
    {
        var valid = Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out var uri) && ModelName.IsMatch(o.Model ?? "")
            && (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback));
        var host = valid ? uri!.Authority : "(ungültig)";
        var standard = valid && string.Equals(uri!.Host, new Uri(RecognitionOptions.DefaultBaseUrl).Host, StringComparison.OrdinalIgnoreCase);
        return new(standard ? "Anthropic, PBC" : "Anderer Server", host, o.Model ?? "", standard ? "USA (Drittland)" : "unbekannt",
            $"{host}|{o.Model}", valid);
    }
}

/// <summary>German texts for what a person sees. The error text of the provider is never among them.</summary>
public static class RecognitionTexts
{
    public static string Failure(RecognitionFailure f) => f switch
    {
        RecognitionFailure.None => "",
        RecognitionFailure.Blocked => "Das Bild wurde nicht gesendet: Die Voraussetzungen für den externen Dienst waren nicht mehr erfüllt.",
        RecognitionFailure.LimitReached => "Das Bild wurde nicht gesendet: Das Limit für Bilder oder Kosten ist erreicht. Du kannst es später noch einmal freigeben.",
        RecognitionFailure.DestinationChanged => "Das Bild wurde nicht gesendet: Das Ziel hat sich seit der Freigabe geändert.",
        RecognitionFailure.ImageChanged => "Das Bild wurde nicht gesendet: Es stimmt nicht mehr mit dem freigegebenen überein.",
        RecognitionFailure.Timeout => "Der Dienst hat nicht rechtzeitig geantwortet. Bitte gib die Daten von Hand ein oder versuche es später noch einmal.",
        RecognitionFailure.RateLimited => "Der Dienst ist gerade überlastet. Bitte gib die Daten von Hand ein oder versuche es später noch einmal.",
        RecognitionFailure.ProviderError => "Der Dienst hat einen Fehler gemeldet. Bitte gib die Daten von Hand ein oder versuche es später noch einmal.",
        RecognitionFailure.NotAccepted => "Der Dienst hat die Anfrage nicht angenommen (Schlüssel, Modell oder Bild). Bitte gib die Daten von Hand ein und melde das der Betreuung der App.",
        RecognitionFailure.Refused => "Der Dienst hat sich geweigert, das Bild zu lesen. Bitte gib die Daten von Hand ein.",
        RecognitionFailure.Truncated => "Die Antwort war zu lang und wurde abgeschnitten. Bitte gib die Daten von Hand ein oder teile die Liste auf mehrere Bilder.",
        RecognitionFailure.InvalidAnswer => "Die Antwort des Dienstes war nicht brauchbar. Bitte gib die Daten von Hand ein.",
        RecognitionFailure.Interrupted => "Die Verarbeitung wurde unterbrochen. Ob das Bild gesendet wurde, ist unklar; es wird nicht noch einmal gesendet. Bitte gib die Daten von Hand ein oder gib es erneut frei.",
        _ => "Nicht erkannt.",
    };
}
