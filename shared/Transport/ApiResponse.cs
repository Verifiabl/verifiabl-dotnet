namespace Verifiabl.Transport;

/// <summary>The last response of a call, with its body already read.</summary>
internal sealed class ApiResponse
{
    internal ApiResponse(int status, string text, string? requestId, TimeSpan? retryAfter)
    {
        Status = status;
        Text = text;
        RequestId = requestId;
        RetryAfter = retryAfter;
    }

    internal int Status { get; }

    /// <summary>The body. It can hold response data, so never put it in an exception or log.</summary>
    internal string Text { get; }

    internal string? RequestId { get; }

    internal TimeSpan? RetryAfter { get; }

    internal bool IsSuccess => Status >= 200 && Status <= 299;
}
