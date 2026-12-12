using Microsoft.AspNetCore.Mvc;

namespace Vereinsmeier.Api.Platform;

/// <summary>Sizes of request bodies. The web server stops reading at the limit and answers 413.</summary>
public static class RequestLimits
{
    /// <summary>Every request without an own limit.</summary>
    public const long Default = 2 * 1024 * 1024;
    /// <summary>A public request that carries only a token.</summary>
    public const long Token = 4 * 1024;

    /// <summary>For an upload: the file and the form around it.</summary>
    public static RequestSizeLimitAttribute File(long maxBytes) => new(maxBytes + 64 * 1024);
}
