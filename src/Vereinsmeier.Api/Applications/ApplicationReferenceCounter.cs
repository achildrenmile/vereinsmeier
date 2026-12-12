namespace Vereinsmeier.Api.Applications;

/// <summary>
/// Last payment reference number per fee year. Applications are deleted after a while; the counter stays, so a late
/// payment with an old reference can never point to somebody else's application.
/// </summary>
public sealed class ApplicationReferenceCounter
{
    public int Year { get; set; }
    public int LastNumber { get; set; }
}
