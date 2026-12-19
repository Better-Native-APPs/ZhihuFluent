namespace ZhihuKernel.Abstractions;

public enum ZhihuErrorKind
{
    Network,
    Unauthorized,
    SignatureRequired,
    RiskControlChallenge,
    RateOrAnomalyLimited,
    NotFound,
    ParseError,
    Unknown
}

public sealed class ZhihuApiException : Exception
{
    public ZhihuErrorKind Kind { get; }
    public int? HttpStatusCode { get; }
    public int? ZhihuErrorCode { get; }
    public string? RedirectUrl { get; }

    public ZhihuApiException(
        ZhihuErrorKind kind,
        string message,
        int? httpStatusCode = null,
        int? zhihuErrorCode = null,
        Exception? innerException = null,
        string? redirectUrl = null)
        : base(message, innerException)
    {
        Kind = kind;
        HttpStatusCode = httpStatusCode;
        ZhihuErrorCode = zhihuErrorCode;
        RedirectUrl = redirectUrl;
    }
}
