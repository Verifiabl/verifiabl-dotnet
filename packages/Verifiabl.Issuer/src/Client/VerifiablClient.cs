using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using Verifiabl.Internal;
using Verifiabl.Transport;

namespace Verifiabl.Client;

/// <summary>
/// Typed client for the Verifiabl issuer API.
/// </summary>
/// <remarks>
/// <para>
/// With OAuth client credentials the client fetches, caches, and refreshes
/// access tokens automatically; a request that fails with 401 is retried exactly
/// once with a fresh token. The client is thread-safe and intended to be created
/// once and reused.
/// </para>
/// <para>
/// Every failure an API call reports derives from <see cref="VerifiablException"/>,
/// so one <c>catch (VerifiablException)</c> covers API errors, auth failures,
/// timeouts, and transport faults.
/// </para>
/// <para>
/// Depend on <see cref="IVerifiablClient"/> where you need to substitute a fake.
/// </para>
/// </remarks>
public sealed class VerifiablClient : IVerifiablClient
{
    /// <summary>Maximum records per batch request. Matches the API's limit.</summary>
    public const int MaxBatchRecords = Wire.MaxBatchRecords;

    private const string IssuerScope = "verifiabl:issuer";

    internal static readonly TimeSpan PooledConnectionLifetime = ApiTransport.PooledConnectionLifetime;

    /// <summary>
    /// Sent as the User-Agent on every request so Verifiabl support can identify
    /// the SDK version behind a call. Unlike some SDKs this carries no usage
    /// telemetry: PII never leaves the issuer, and neither does anything else.
    /// </summary>
    private static readonly string UserAgent = ApiTransport.UserAgentFor(
        "verifiabl-issuer-dotnet",
        typeof(VerifiablClient).Assembly);

    private readonly ApiTransport _transport;

    /// <summary>
    /// The backoff sleep between retry attempts. A seam so tests can advance
    /// without real delay; production uses <see cref="Task.Delay(TimeSpan, CancellationToken)"/>.
    /// </summary>
    internal Func<TimeSpan, CancellationToken, Task> DelayAsync
    {
        get => _transport.DelayAsync;
        set => _transport.DelayAsync = value;
    }

    /// <summary>Create a client. See <see cref="VerifiablClientOptions"/>.</summary>
    public VerifiablClient(VerifiablClientOptions options)
    {
        ValidateOptions(options);

        var credentials = (VerifiablAuth.ClientCredentialsAuth)options.Auth!;
        var settings = new TransportSettings(
            baseUrl: IssuerBaseUrlFor(options),
            tokenUrl: TokenUrlFor(credentials, options.Environment),
            clientId: credentials.ClientId,
            clientSecret: credentials.ClientSecret,
            scope: IssuerScope,
            timeout: options.Timeout,
            maxRetries: options.MaxRetries,
            httpClient: options.HttpClient,
            userAgent: UserAgent)
        {
            Observer = HookObserver.For(options),
        };
        _transport = new ApiTransport(settings, Errors.Instance);
    }

    internal static void ValidateOptions(VerifiablClientOptions options)
    {
        if (options is null)
        {
            throw new ArgumentNullException(nameof(options));
        }

        VerifiablAuth auth = options.Auth
            ?? throw new ArgumentException(
                "Auth is required: pass VerifiablAuth.ClientCredentials(...).",
                nameof(options));

        VerifiablEndpoints.Validate(
            options.Environment,
            $"{nameof(options)}.{nameof(options.Environment)}");
        TokenUrlFor((VerifiablAuth.ClientCredentialsAuth)auth, options.Environment);
        IssuerBaseUrlFor(options);
        TransportSettings.ValidateLimits(
            options.Timeout,
            options.MaxRetries,
            $"{nameof(options)}.{nameof(options.Timeout)}",
            $"{nameof(options)}.{nameof(options.MaxRetries)}");
    }

    /// <inheritdoc />
    public Task<RegisterNonPiiResponse> RegisterNonPiiAsync(
        RegisterNonPiiRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        // The reference is minted client-side (or taken from the request), which
        // puts the API on its idempotent path: replaying the same reference with
        // identical content returns the stored record as "duplicate" instead of
        // creating a second one, so ambiguous failures are safe to retry.
        string reference = request.VerifiablReference is null
            ? Verifiabl.VerifiablReference.Generate()
            : Verifiabl.VerifiablReference.Validate(
                request.VerifiablReference,
                $"{nameof(request)}.{nameof(request.VerifiablReference)}");
        JsonObject body = Wire.ToWire(request, reference);
        return PostAsync(
            "/v1/registerNonPII",
            body,
            Wire.RegistrationFromWire,
            idempotent: true,
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<RegisterAndBuildBarcodeResponse> RegisterAndBuildBarcodeAsync(
        RegisterAndBuildBarcodeRequest request,
        CancellationToken cancellationToken = default)
    {
        JsonObject body = Wire.ToWire(request);
        // The API mints this endpoint's reference and cannot deduplicate a
        // resend, so only failures enforced before processing (429) are retried.
        return PostAsync(
            "/v1/registerAndBuildBarcode",
            body,
            Wire.RegisterAndBuildBarcodeFromWire,
            idempotent: false,
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<RegisterNonPiiBatchResponse> RegisterNonPiiBatchAsync(
        IEnumerable<BatchRecord> records,
        CancellationToken cancellationToken = default)
    {
        if (records is null)
        {
            throw new ArgumentNullException(nameof(records));
        }

        List<BatchRecord> input = records.ToList();
        var prepared = Wire.PrepareBatch(input);
        var results = new BatchRecordResult[input.Count];
        foreach (KeyValuePair<int, BatchRecordResult> error in prepared.Errors)
        {
            results[error.Key] = error.Value;
        }
        if (prepared.SentIndices.Count == 0)
        {
            return Task.FromResult(new RegisterNonPiiBatchResponse(results));
        }

        // References make retries safe. Invalid payslips are omitted locally;
        // results still retain the input order and external correlation ids.
        return MergeBatchResponseAsync(prepared.Body, prepared.SentIndices, results, cancellationToken);
    }

    private async Task<RegisterNonPiiBatchResponse> MergeBatchResponseAsync(
        JsonObject body,
        IReadOnlyList<int> sentIndices,
        BatchRecordResult[] results,
        CancellationToken cancellationToken)
    {
        RegisterNonPiiBatchResponse response = await PostAsync(
            "/v1/registerNonPIIBatch", body, Wire.BatchFromWire,
            idempotent: true, cancellationToken).ConfigureAwait(false);
        if (response.Results.Count != sentIndices.Count)
        {
            throw new VerifiablTransportException(
                $"Batch response contained {response.Results.Count} results for {sentIndices.Count} sent records.");
        }
        for (int index = 0; index < sentIndices.Count; index++)
        {
            results[sentIndices[index]] = response.Results[index];
        }
        return new RegisterNonPiiBatchResponse(results);
    }

    private async Task<T> PostAsync<T>(
        string path,
        JsonObject body,
        Func<JsonElement, T> parseResponse,
        bool idempotent,
        CancellationToken cancellationToken)
    {
        ApiResponse response = await _transport.PostAsync(
            path,
            body,
            idempotencyKey: null,
            idempotent,
            cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccess)
        {
            throw VerifiablApiException.FromResponse(
                response.Status,
                ParseErrorBody(response),
                response.RequestId,
                response.RetryAfter);
        }

        using JsonDocument document = _transport.ParseSuccessBody(response);
        try
        {
            return parseResponse(document.RootElement);
        }
        catch (FormatException exception)
        {
            throw new VerifiablTransportException(exception.Message, exception);
        }
    }

    private static VerifiablErrorBody? ParseErrorBody(ApiResponse response)
    {
        using JsonDocument? document = ApiTransport.TryParseErrorBody(response);
        return document is null ? null : Wire.ErrorBodyFromWire(document.RootElement);
    }

    private static string IssuerBaseUrlFor(VerifiablClientOptions options) =>
        options.IssuerBaseUrl is null
            ? VerifiablEndpoints.IssuerBaseUrlFor(options.Environment)
            : TransportUrls.ValidateBaseUrl(
                options.IssuerBaseUrl,
                nameof(VerifiablClientOptions.IssuerBaseUrl),
                $"options.{nameof(VerifiablClientOptions.IssuerBaseUrl)}");

    private static string TokenUrlFor(VerifiablAuth.ClientCredentialsAuth auth, VerifiablEnvironment environment) =>
        auth.TokenUrl is null
            ? VerifiablEndpoints.TokenUrlFor(environment)
            : TransportUrls.ValidateTokenUrl(auth.TokenUrl);

    private sealed class Errors : ITransportErrors
    {
        internal static readonly Errors Instance = new();

        public Exception Transport(
            string message,
            Exception? innerException,
            int? status,
            string? requestId,
            bool isRetryable) =>
            new VerifiablTransportException(message, innerException);

        public Exception Timeout(string path, TimeSpan timeout) =>
            new VerifiablTimeoutException(
                $"The Verifiabl API call to {path} did not complete within {timeout.TotalSeconds:0.###} seconds.",
                timeout);

        public Exception Auth(string message, int? status, TimeSpan? retryAfter, Exception? innerException) =>
            new VerifiablAuthException(message, status, retryAfter, innerException);
    }

    /// <summary>Reports API requests to <see cref="VerifiablClientOptions"/> hooks.</summary>
    private sealed class HookObserver : ITransportObserver
    {
        private readonly Action<VerifiablRequestEvent>? _onRequest;
        private readonly Action<VerifiablResponseEvent>? _onResponse;
        private readonly Action<VerifiablErrorEvent>? _onError;

        private HookObserver(VerifiablClientOptions options)
        {
            _onRequest = options.OnRequest;
            _onResponse = options.OnResponse;
            _onError = options.OnError;
        }

        internal static HookObserver? For(VerifiablClientOptions options) =>
            options.OnRequest is null && options.OnResponse is null && options.OnError is null
                ? null
                : new HookObserver(options);

        public void OnRequest(string url, string path) =>
            _onRequest?.Invoke(new VerifiablRequestEvent(url, path));

        public void OnResponse(string url, string path, int status, double durationMs, string? requestId) =>
            _onResponse?.Invoke(new VerifiablResponseEvent(url, path, status, durationMs, requestId));

        public void OnError(string url, string path, double durationMs, Exception exception) =>
            _onError?.Invoke(new VerifiablErrorEvent(url, path, durationMs, exception));
    }
}
