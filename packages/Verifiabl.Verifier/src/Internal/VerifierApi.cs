using System.Text.Json;
using System.Text.Json.Nodes;
using Verifiabl.Transport;

namespace Verifiabl.Verifier.Internal;

/// <summary>
/// Calls the verification API through the shared <see cref="ApiTransport"/>
/// and maps its responses and faults to <see cref="VerifierException"/> types.
/// </summary>
/// <remarks>
/// Every attempt of a call sends the same <c>Idempotency-Key</c>, so the API
/// charges a retried verification once. That makes every failure safe to retry.
/// </remarks>
internal sealed class VerifierApi
{
    private const string VerifierScope = "verifiabl:verifier";

    private static readonly string UserAgent = ApiTransport.UserAgentFor(
        "verifiabl-verifier-dotnet",
        typeof(VerifierApi).Assembly);

    private readonly ApiTransport _transport;

    internal VerifierApi(VerifierClientOptions options)
    {
        Validate(options);

        var credentials = (VerifierAuth.ClientCredentialsAuth)options.Auth!;
        var settings = new TransportSettings(
            baseUrl: BaseUrlFor(options),
            tokenUrl: TokenUrlFor(credentials, options.Environment),
            clientId: credentials.ClientId,
            clientSecret: credentials.ClientSecret,
            scope: VerifierScope,
            timeout: options.Timeout,
            maxRetries: options.MaxRetries,
            httpClient: options.HttpClient,
            userAgent: UserAgent);
        _transport = new ApiTransport(settings, Errors.Instance);
    }

    internal Func<TimeSpan, CancellationToken, Task> DelayAsync
    {
        get => _transport.DelayAsync;
        set => _transport.DelayAsync = value;
    }

    internal static void Validate(VerifierClientOptions options)
    {
        if (options is null)
        {
            throw new ArgumentNullException(nameof(options));
        }

        VerifierAuth auth = options.Auth
            ?? throw new ArgumentException(
                "Auth is required: pass VerifierAuth.ClientCredentials(...).",
                nameof(options));

        Endpoints.Validate(options.Environment, $"{nameof(options)}.{nameof(options.Environment)}");
        TokenUrlFor((VerifierAuth.ClientCredentialsAuth)auth, options.Environment);
        BaseUrlFor(options);
        TransportSettings.ValidateLimits(
            options.Timeout,
            options.MaxRetries,
            $"{nameof(options)}.{nameof(options.Timeout)}",
            $"{nameof(options)}.{nameof(options.MaxRetries)}");
    }

    /// <summary>
    /// POST <paramref name="body"/> to <paramref name="path"/> and parse a 2xx
    /// response. A non-2xx response throws a <see cref="VerifierException"/>.
    /// </summary>
    internal async Task<T> PostAsync<T>(
        string path,
        JsonObject body,
        Guid idempotencyKey,
        Func<JsonElement, string?, T> parseResponse,
        CancellationToken cancellationToken)
    {
        ApiResponse response = await _transport.PostAsync(
            path,
            body,
            idempotencyKey.ToString("D"),
            idempotent: true,
            cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccess)
        {
            throw ErrorFromResponse(response);
        }

        using JsonDocument document = _transport.ParseSuccessBody(response);
        try
        {
            return parseResponse(document.RootElement, response.RequestId);
        }
        catch (FormatException exception)
        {
            throw new VerifierTransportException(exception.Message, exception, isRetryable: false)
            {
                Status = response.Status,
                RequestId = response.RequestId,
            };
        }
    }

    private static VerifierException ErrorFromResponse(ApiResponse response)
    {
        int status = response.Status;
        VerifierErrorBody? body = ParseErrorBody(response);

        // By status, not code: a gateway can refuse credentials without a Verifiabl body.
        if (status is 401 or 403)
        {
            return new VerifierAuthException($"Verifiabl refused the credentials with status {status}.")
            {
                Status = status,
                Code = body?.Code ?? (status == 401 ? VerifierErrorCodes.Unauthorized : VerifierErrorCodes.Forbidden),
                RequestId = response.RequestId,
                RetryAfter = response.RetryAfter,
            };
        }

        if (body is null || !VerifierErrorCodes.IsRejection(body.Code))
        {
            return VerifierServiceException.FromResponse(status, body, response.RequestId, response.RetryAfter);
        }

        return new VerifierRejectedException(body.Code, body.Error)
        {
            Status = status,
            RequestId = response.RequestId,
            Reason = body.Reason,
            Detail = body.Detail,
        };
    }

    private static VerifierErrorBody? ParseErrorBody(ApiResponse response)
    {
        using JsonDocument? document = ApiTransport.TryParseErrorBody(response);
        return document is null ? null : Wire.ErrorBodyFromWire(document.RootElement);
    }

    private static string BaseUrlFor(VerifierClientOptions options) =>
        options.VerifierBaseUrl is null
            ? Endpoints.VerifierBaseUrlFor(options.Environment)
            : TransportUrls.ValidateBaseUrl(
                options.VerifierBaseUrl,
                nameof(VerifierClientOptions.VerifierBaseUrl),
                $"options.{nameof(VerifierClientOptions.VerifierBaseUrl)}");

    private static string TokenUrlFor(VerifierAuth.ClientCredentialsAuth auth, VerifierEnvironment environment) =>
        auth.TokenUrl is null ? Endpoints.TokenUrlFor(environment) : TransportUrls.ValidateTokenUrl(auth.TokenUrl);

    private sealed class Errors : ITransportErrors
    {
        internal static readonly Errors Instance = new();

        public Exception Transport(
            string message,
            Exception? innerException,
            int? status,
            string? requestId,
            bool isRetryable) =>
            new VerifierTransportException(message, innerException, isRetryable)
            {
                Status = status,
                RequestId = requestId,
            };

        public Exception Timeout(string path, TimeSpan timeout) =>
            new VerifierTimeoutException(
                $"The Verifiabl verification did not complete within {timeout.TotalSeconds:0.###} seconds.",
                timeout);

        public Exception Auth(string message, int? status, TimeSpan? retryAfter, Exception? innerException) =>
            new VerifierAuthException(message, innerException)
            {
                Status = status,
                RetryAfter = retryAfter,
            };
    }
}
