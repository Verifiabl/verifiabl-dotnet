namespace Verifiabl.Client;

/// <summary>
/// Thrown when an OAuth access token cannot be obtained. <see cref="Status"/> is
/// the HTTP status returned by the token endpoint, or null when the request
/// itself failed.
/// </summary>
public sealed class VerifiablAuthException : VerifiablException
{
    internal VerifiablAuthException(string message, int? status, TimeSpan? retryAfter, Exception? innerException)
        : base(message, innerException)
    {
        Status = status;
        RetryAfter = retryAfter;
    }

    /// <summary>HTTP status returned by the token endpoint, when one was received.</summary>
    public int? Status { get; }

    /// <summary>
    /// Wait the token endpoint asked for in <c>Retry-After</c>. Null if absent
    /// or unusable. Does not mean a retry will succeed.
    /// </summary>
    public TimeSpan? RetryAfter { get; }
}
