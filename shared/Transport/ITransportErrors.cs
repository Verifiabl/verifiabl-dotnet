namespace Verifiabl.Transport;

/// <summary>
/// Builds a package's public exception types, so the shared transport throws
/// the same exceptions each package documents.
/// </summary>
internal interface ITransportErrors
{
    /// <summary>A network fault, or a response the SDK could not read.</summary>
    Exception Transport(string message, Exception? innerException, int? status, string? requestId, bool isRetryable);

    /// <summary>The call's deadline passed.</summary>
    Exception Timeout(string path, TimeSpan timeout);

    /// <summary>The OAuth token request failed, after any retries.</summary>
    Exception Auth(string message, int? status, TimeSpan? retryAfter, Exception? innerException);
}
