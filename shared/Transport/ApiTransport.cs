#if NET472
using System.Net;
#endif
using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Verifiabl.Transport;

/// <summary>
/// Sends authenticated JSON requests to a Verifiabl API. It fetches, caches and
/// refreshes OAuth tokens, retries a 401 once with a fresh token, retries
/// transient failures and applies one deadline to the whole call. It is
/// thread-safe.
/// </summary>
/// <remarks>
/// Each package compiles its own copy of this source, so the packages share
/// behaviour without a shared assembly. Package-specific errors come from
/// <see cref="ITransportErrors"/>.
/// </remarks>
internal sealed class ApiTransport
{
    internal static readonly TimeSpan PooledConnectionLifetime = TimeSpan.FromMinutes(2);

    private const string RequestIdHeader = "X-Request-Id";
    private const string IdempotencyKeyHeader = "Idempotency-Key";

    /// <summary>Maximum time before expiry that an OAuth token is treated as stale.</summary>
    private static readonly TimeSpan MaxTokenRefreshBuffer = TimeSpan.FromSeconds(60);

    /// <summary>
    /// How long a shared token request may run, retries included. It outlives
    /// the call that started it, so it needs a bound of its own. The Ruby SDK
    /// uses the same limit.
    /// </summary>
    private static readonly TimeSpan DefaultTokenRequestTimeout = TimeSpan.FromSeconds(10);

    private const double RetryBaseDelaySeconds = 0.5;
    private const double RetryMaxDelaySeconds = 8.0;
#if !NET6_0_OR_GREATER
    private static readonly Random JitterRandom = new();
#endif

    private static readonly Lazy<HttpClient> SharedHttpClient = new(CreateSharedHttpClient);

    private readonly TransportSettings _settings;
    private readonly ITransportErrors _errors;
    private readonly HttpClient _httpClient;
    private readonly object _tokenLock = new();
    private volatile CachedToken? _tokenCache;

    private Task<TokenOutcome>? _tokenRequest;

    internal ApiTransport(TransportSettings settings, ITransportErrors errors)
    {
        _settings = settings;
        _errors = errors;
        _httpClient = settings.HttpClient ?? SharedHttpClient.Value;
#if NET472
        if (settings.HttpClient is null)
        {
            // .NET Framework pools connections through ServicePointManager, per origin.
            ConfigureConnectionLease(new Uri(settings.BaseUrl));
            ConfigureConnectionLease(new Uri(settings.TokenUrl));
        }
#endif
    }

    /// <summary>
    /// The backoff sleep between retry attempts. A seam so tests can advance
    /// without real delay; production uses <see cref="Task.Delay(TimeSpan, CancellationToken)"/>.
    /// </summary>
    internal Func<TimeSpan, CancellationToken, Task> DelayAsync { get; set; } = Task.Delay;

    /// <summary>The bound on a shared token request. A seam so tests need not wait 10 seconds.</summary>
    internal TimeSpan TokenRequestTimeout { get; set; } = DefaultTokenRequestTimeout;

    /// <summary>The wall clock for token expiry and Retry-After dates. A seam so tests can age a token.</summary>
    internal Func<DateTimeOffset> UtcNow { get; set; } = () => DateTimeOffset.UtcNow;

    /// <summary>Runs on the token request's thread once it has cached its token. A seam for tests.</summary>
    internal Action? TokenPublished { get; set; }

    /// <summary>
    /// Whether a status can be retried. 429 always can: rate limits apply
    /// before any processing. 408 and 5xx can arrive after the API has done the
    /// work, so they are retried only when a resend cannot repeat it.
    /// </summary>
    internal static bool IsRetryableStatus(int status, bool idempotent)
    {
        if (status == 429)
        {
            return true;
        }

        return idempotent && (status == 408 || (status >= 500 && status <= 599));
    }

    /// <summary>The User-Agent for a package: its name, NuGet version and runtime. It carries no telemetry.</summary>
    internal static string UserAgentFor(string product, Assembly assembly) =>
        $"{product}/{PackageVersion(assembly)} ({System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription})";

    /// <summary>
    /// POST <paramref name="body"/> to <paramref name="path"/> and return the
    /// last response, retrying while retries and time remain. Network faults
    /// and timeouts throw the package's errors; any HTTP status is returned.
    /// Every attempt sends <paramref name="idempotencyKey"/> when it is not null.
    /// <paramref name="idempotent"/> says whether a resend cannot repeat the
    /// API's work; only 429 is retried otherwise.
    /// </summary>
    internal async Task<ApiResponse> PostAsync(
        string path,
        JsonObject body,
        string? idempotencyKey,
        bool idempotent,
        CancellationToken cancellationToken)
    {
        string json = body.ToJsonString();

        // One deadline covers the whole call: token requests, requests, the 401
        // refresh, and every retry with its wait.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_settings.Timeout);
        var budget = new RetryBudget(_settings.MaxRetries, _settings.Timeout);

        try
        {
            while (true)
            {
                ApiResponse response;
                try
                {
                    response = await SendWithAuthAsync(path, json, idempotencyKey, budget, deadline.Token).ConfigureAwait(false);
                }
                catch (HttpRequestException) when (idempotent)
                {
                    // A network fault while sending or reading the body. Only a
                    // call that cannot repeat the API's work is sent again.
                    TimeSpan backoff = budget.NextBackoff();
                    if (!budget.TryTake(backoff))
                    {
                        throw;
                    }

                    await DelayAsync(backoff, deadline.Token).ConfigureAwait(false);
                    continue;
                }

                if (IsRetryableStatus(response.Status, idempotent))
                {
                    // A server-provided Retry-After is never shortened.
                    TimeSpan delay = response.RetryAfter ?? budget.NextBackoff();
                    if (budget.TryTake(delay))
                    {
                        await DelayAsync(delay, deadline.Token).ConfigureAwait(false);
                        continue;
                    }
                }

                return response;
            }
        }
        catch (HttpRequestException exception)
        {
            throw _errors.Transport(
                $"The Verifiabl API call to {path} failed with a transport error: {exception.Message}",
                exception,
                status: null,
                requestId: null,
                isRetryable: true);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw _errors.Timeout(path, _settings.Timeout);
        }
    }

    /// <summary>
    /// Parse a 2xx body. An empty or invalid body throws the package's
    /// transport error without the parser's exception, whose message can quote
    /// the body.
    /// </summary>
    internal JsonDocument ParseSuccessBody(ApiResponse response)
    {
        if (string.IsNullOrWhiteSpace(response.Text))
        {
            throw _errors.Transport(
                $"Verifiabl API returned an empty response body with status {response.Status}.",
                innerException: null,
                response.Status,
                response.RequestId,
                isRetryable: false);
        }

        try
        {
            return JsonDocument.Parse(response.Text);
        }
        catch (JsonException)
        {
            throw _errors.Transport(
                $"Verifiabl API returned invalid JSON with status {response.Status}.",
                innerException: null,
                response.Status,
                response.RequestId,
                isRetryable: false);
        }
    }

    /// <summary>Parse an error body, or return null when it is empty or not a JSON object.</summary>
    internal static JsonDocument? TryParseErrorBody(ApiResponse response)
    {
        if (string.IsNullOrWhiteSpace(response.Text))
        {
            return null;
        }

        try
        {
            var document = JsonDocument.Parse(response.Text);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                return document;
            }

            document.Dispose();
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Send one request, refreshing the OAuth token and retrying exactly once on a 401.</summary>
    private async Task<ApiResponse> SendWithAuthAsync(
        string path,
        string json,
        string? idempotencyKey,
        RetryBudget budget,
        CancellationToken cancellationToken)
    {
        (ApiResponse response, string bearerToken) =
            await SendAsync(path, json, idempotencyKey, budget, cancellationToken).ConfigureAwait(false);

        if (response.Status == 401)
        {
            InvalidateRejectedToken(bearerToken);
            (response, _) = await SendAsync(path, json, idempotencyKey, budget, cancellationToken).ConfigureAwait(false);
        }

        return response;
    }

    private void InvalidateRejectedToken(string bearerToken)
    {
        // Cache publication and invalidation share the lock: a late 401 must
        // not clear a token another caller has just refreshed.
        lock (_tokenLock)
        {
            CachedToken? current = _tokenCache;
            if (current is not null && current.AccessToken == bearerToken)
            {
                _tokenCache = null;
            }
        }
    }

    private async Task<(ApiResponse Response, string BearerToken)> SendAsync(
        string path,
        string json,
        string? idempotencyKey,
        RetryBudget budget,
        CancellationToken cancellationToken)
    {
        string url = _settings.BaseUrl + path;
        var stopwatch = Stopwatch.StartNew();
        string token = await GetBearerTokenAsync(budget, cancellationToken).ConfigureAwait(false);
        Observe(observer => observer.OnRequest(url, path));

        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.TryAddWithoutValidation("User-Agent", _settings.UserAgent);
        if (idempotencyKey is not null)
        {
            request.Headers.TryAddWithoutValidation(IdempotencyKeyHeader, idempotencyKey);
        }

        request.Content = new StringContent(json, Encoding.UTF8, "application/json");

        HttpResponseMessage message;
        try
        {
            message = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Observe(observer => observer.OnError(url, path, stopwatch.Elapsed.TotalMilliseconds, exception));
            throw;
        }

        using (message)
        {
            int status = (int)message.StatusCode;
            string? requestId = ExtractRequestId(message);
            Observe(observer => observer.OnResponse(url, path, status, stopwatch.Elapsed.TotalMilliseconds, requestId));

            // Read inside the attempt, so a fault while reading the body is
            // retried like any other network fault.
            string text = await ReadBodyAsync(message, cancellationToken).ConfigureAwait(false);
            return (new ApiResponse(status, text, requestId, ReadRetryAfter(message)), token);
        }
    }

    private void Observe(Action<ITransportObserver> report)
    {
        ITransportObserver? observer = _settings.Observer;
        if (observer is null)
        {
            return;
        }

        try
        {
            report(observer);
        }
        catch
        {
            // Observability hooks must not change API request behaviour.
        }
    }

    private async Task<string> GetBearerTokenAsync(RetryBudget budget, CancellationToken cancellationToken)
    {
        CachedToken? cached = _tokenCache;
        if (cached is not null && cached.IsReusable(UtcNow()))
        {
            return cached.AccessToken;
        }

        // Single-flight: concurrent callers wait on one token request and
        // share its result, including a failure after its retries.
        Task<TokenOutcome> request;
        lock (_tokenLock)
        {
            cached = _tokenCache;
            if (cached is not null && cached.IsReusable(UtcNow()))
            {
                return cached.AccessToken;
            }

            if (_tokenRequest is null)
            {
                // The request outlives its starter, so a cancelled call must not start one.
                cancellationToken.ThrowIfCancellationRequested();
                _tokenRequest = Task.Run(() => RequestSharedTokenAsync(budget));
            }

            request = _tokenRequest;
        }

        // Each caller stops waiting at its own deadline or cancellation; the
        // request carries on for the callers still waiting.
        TokenOutcome outcome = await WaitAsync(request, cancellationToken).ConfigureAwait(false);
        if (outcome.Failure is not null)
        {
            throw outcome.Failure.ToException(_errors);
        }

        return outcome.Token!.AccessToken;
    }

    private async Task<TokenOutcome> RequestSharedTokenAsync(RetryBudget budget)
    {
        TokenOutcome outcome;
        try
        {
            outcome = await RequestBoundedTokenAsync(budget).ConfigureAwait(false);
        }
        catch
        {
            Retire(token: null);
            throw;
        }

        Retire(outcome.Token);
        return outcome;
    }

    private async Task<TokenOutcome> RequestBoundedTokenAsync(RetryBudget budget)
    {
        using var bound = new CancellationTokenSource(TokenRequestTimeout);
        var elapsed = Stopwatch.StartNew();
        try
        {
            return await RequestAccessTokenAsync(budget, elapsed, bound.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (bound.IsCancellationRequested)
        {
            return new TokenOutcome(null, TokenFailure.TimedOut(TokenRequestTimeout));
        }
    }

    /// <summary>
    /// Cache the request's token, if it got one, and retire the request in one
    /// step. A call that rejects the new token with a 401 must then start a new
    /// request, not join this one and get the rejected token back.
    /// </summary>
    private void Retire(CachedToken? token)
    {
        lock (_tokenLock)
        {
            if (token is not null)
            {
                _tokenCache = token;
            }

            // No request starts while this one is in flight, and it retires
            // once, so this never clears a newer request.
            _tokenRequest = null;
        }

        if (token is not null)
        {
            TokenPublished?.Invoke();
        }
    }

    private async Task<TokenOutcome> RequestAccessTokenAsync(
        RetryBudget budget,
        Stopwatch elapsed,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            (CachedToken? token, TokenFailure? failure) =
                await TryRequestAccessTokenAsync(cancellationToken).ConfigureAwait(false);
            if (failure is null)
            {
                return new TokenOutcome(token, null);
            }

            // A server-provided Retry-After is never shortened.
            TimeSpan delay = failure.RetryAfter ?? budget.NextBackoff();
            if (!failure.IsRetryable
                || delay >= TokenRequestTimeout - elapsed.Elapsed
                || !budget.TryTake(delay))
            {
                return new TokenOutcome(null, failure);
            }

            await DelayAsync(delay, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<T> WaitAsync<T>(Task<T> task, CancellationToken cancellationToken)
    {
#if NET6_0_OR_GREATER
        return await task.WaitAsync(cancellationToken).ConfigureAwait(false);
#else
        if (!cancellationToken.CanBeCanceled)
        {
            return await task.ConfigureAwait(false);
        }

        var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (cancellationToken.Register(() => cancelled.TrySetResult(true)))
        {
            if (await Task.WhenAny(task, cancelled.Task).ConfigureAwait(false) != task)
            {
                throw new OperationCanceledException(cancellationToken);
            }
        }

        return await task.ConfigureAwait(false);
#endif
    }

    // Token failures carry no RequestId: the token endpoint is the identity
    // provider, not a Verifiabl API service, so support cannot look its IDs up.
    private async Task<(CachedToken? Token, TokenFailure? Failure)> TryRequestAccessTokenAsync(
        CancellationToken cancellationToken)
    {
        var body = new JsonObject
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = _settings.ClientId,
            ["client_secret"] = _settings.ClientSecret,
            ["audience"] = _settings.BaseUrl,
            ["scope"] = _settings.Scope,
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, _settings.TokenUrl)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.TryAddWithoutValidation("User-Agent", _settings.UserAgent);

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return (null, TokenFailure.Unreachable(exception));
        }

        using (response)
        {
            TimeSpan? retryAfter = ReadRetryAfter(response);
            if (!response.IsSuccessStatusCode)
            {
                int status = (int)response.StatusCode;
                return (null, new TokenFailure(
                    $"Verifiabl OAuth token request failed with status {status}.",
                    status,
                    retryAfter,
                    innerException: null,
                    IsRetryableStatus(status, idempotent: true)));
            }

            string text;
            try
            {
                text = await ReadBodyAsync(response, cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException exception)
            {
                return (null, TokenFailure.Unreachable(exception));
            }

            return ParseToken(text, (int)response.StatusCode, retryAfter);
        }
    }

    private (CachedToken? Token, TokenFailure? Failure) ParseToken(string text, int status, TimeSpan? retryAfter)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(text);
        }
        catch (JsonException)
        {
            return (null, TokenFailure.Malformed("Verifiabl OAuth token response was not valid JSON.", status, retryAfter));
        }

        using (document)
        {
            TokenResponse? token = TokenResponse.FromWire(document.RootElement);
            if (token is null)
            {
                return (null, TokenFailure.Malformed("Verifiabl OAuth token response had an unexpected shape.", status, retryAfter));
            }

            DateTimeOffset issuedAt = UtcNow();
            return (new CachedToken(
                token.AccessToken,
                issuedAt,
                issuedAt + TimeSpan.FromSeconds(token.ExpiresInSeconds)), null);
        }
    }

    private TimeSpan? ReadRetryAfter(HttpResponseMessage response)
    {
        RetryConditionHeaderValue? retryAfter = response.Headers.RetryAfter;
        if (retryAfter?.Delta is TimeSpan delta && delta > TimeSpan.Zero)
        {
            return delta;
        }

        if (retryAfter?.Date is DateTimeOffset date)
        {
            TimeSpan until = date - UtcNow();
            if (until > TimeSpan.Zero)
            {
                return until;
            }
        }

        return null;
    }

    private static TimeSpan BackoffDelay(int attempt)
    {
        // Exponential backoff with equal jitter: half fixed, half random, so
        // concurrent retries neither thunder together nor collapse to zero.
        double capped = Math.Min(RetryMaxDelaySeconds, RetryBaseDelaySeconds * Math.Pow(2, attempt - 1));
#if NET6_0_OR_GREATER
        double jitter = Random.Shared.NextDouble();
#else
        double jitter;
        lock (JitterRandom)
        {
            jitter = JitterRandom.NextDouble();
        }
#endif

        return TimeSpan.FromSeconds(capped / 2 + (capped / 2 * jitter));
    }

    /// <summary>
    /// The NuGet package version, including any prerelease label. The assembly
    /// version drops the label, and the informational version may carry a
    /// <c>+commit</c> suffix that support does not need.
    /// </summary>
    private static string PackageVersion(Assembly assembly)
    {
        string? informational = assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;
        if (string.IsNullOrEmpty(informational))
        {
            return "0.0.0";
        }

        int metadata = informational!.IndexOf('+');
        return metadata < 0 ? informational : informational.Substring(0, metadata);
    }

    private static HttpClient CreateSharedHttpClient()
    {
#if NET8_0_OR_GREATER
        // Recycle pooled connections so long-lived processes pick up DNS changes.
        var handler = new SocketsHttpHandler { PooledConnectionLifetime = PooledConnectionLifetime };
        var client = new HttpClient(handler);
#else
        // .NET Framework pools connections through ServicePointManager instead;
        // the constructor sets the lease for each origin a client uses.
        var client = new HttpClient();
#endif
        // The SDK applies its own per-call deadline.
        client.Timeout = System.Threading.Timeout.InfiniteTimeSpan;
        return client;
    }

#if NET472
    private static void ConfigureConnectionLease(Uri uri)
    {
        ServicePointManager.FindServicePoint(uri).ConnectionLeaseTimeout =
            (int)PooledConnectionLifetime.TotalMilliseconds;
    }
#endif

    private static async Task<string> ReadBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.Content is null)
        {
            return string.Empty;
        }

#if NET5_0_OR_GREATER
        byte[] bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
#else
        // HttpClient's default ResponseContentRead buffers the body under the
        // send token. .NET Framework has no cancellable ReadAsByteArrayAsync overload.
        cancellationToken.ThrowIfCancellationRequested();
        byte[] bytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
#endif
        return BodyEncoding(response.Content.Headers.ContentType?.CharSet).GetString(bytes).TrimStart('\uFEFF');
    }

    // ReadAsStringAsync throws on an unknown charset, which would stop a 401
    // refresh or a retry. The API sends UTF-8, so fall back to it.
    private static Encoding BodyEncoding(string? charset)
    {
        if (string.IsNullOrWhiteSpace(charset))
        {
            return Encoding.UTF8;
        }

        try
        {
            return Encoding.GetEncoding(charset!.Trim('"'));
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException)
        {
            return Encoding.UTF8;
        }
    }

    private static string? ExtractRequestId(HttpResponseMessage response)
    {
        return response.Headers.TryGetValues(RequestIdHeader, out IEnumerable<string>? values)
            ? values.FirstOrDefault()
            : null;
    }

    /// <summary>
    /// The retries and time one call has left. Token requests and API requests
    /// draw on the same budget, so a token outage cannot multiply a call's attempts.
    /// </summary>
    private sealed class RetryBudget
    {
        private readonly int _maxRetries;
        private readonly TimeSpan _timeout;
        private readonly Stopwatch _elapsed = Stopwatch.StartNew();
        private int _used;

        internal RetryBudget(int maxRetries, TimeSpan timeout)
        {
            _maxRetries = maxRetries;
            _timeout = timeout;
        }

        internal TimeSpan NextBackoff() => BackoffDelay(_used + 1);

        /// <summary>
        /// Spend one retry if one is left and a wait of <paramref name="delay"/>
        /// ends before the deadline. A wait that would outlast it ends the call
        /// with the last failure instead, so the caller sees the fault and its
        /// Retry-After, not a timeout.
        /// </summary>
        internal bool TryTake(TimeSpan delay)
        {
            if (_used >= _maxRetries || delay >= _timeout - _elapsed.Elapsed)
            {
                return false;
            }

            _used++;
            return true;
        }
    }

    /// <summary>
    /// A failed token request. It keeps what the package's exception needs, so
    /// each caller that shares the failure gets its own exception.
    /// </summary>
    private sealed class TokenFailure
    {
        internal TokenFailure(string message, int? status, TimeSpan? retryAfter, Exception? innerException, bool isRetryable)
        {
            Message = message;
            Status = status;
            RetryAfter = retryAfter;
            InnerException = innerException;
            IsRetryable = isRetryable;
        }

        internal string Message { get; }

        internal int? Status { get; }

        internal TimeSpan? RetryAfter { get; }

        internal Exception? InnerException { get; }

        /// <summary>Whether the SDK sends the token request again.</summary>
        internal bool IsRetryable { get; }

        internal static TokenFailure Unreachable(Exception exception) =>
            new("Could not reach the Verifiabl OAuth token endpoint.", null, null, exception, isRetryable: true);

        internal static TokenFailure TimedOut(TimeSpan limit) =>
            new($"The Verifiabl OAuth token request did not finish within {limit.TotalSeconds:0.###} seconds.", null, null, null, isRetryable: false);

        internal static TokenFailure Malformed(string message, int status, TimeSpan? retryAfter) =>
            new(message, status, retryAfter, null, isRetryable: false);

        internal Exception ToException(ITransportErrors errors) => errors.Auth(Message, Status, RetryAfter, InnerException);
    }

    private sealed class TokenOutcome
    {
        internal TokenOutcome(CachedToken? token, TokenFailure? failure)
        {
            Token = token;
            Failure = failure;
        }

        internal CachedToken? Token { get; }

        internal TokenFailure? Failure { get; }
    }

    private sealed class CachedToken
    {
        internal CachedToken(string accessToken, DateTimeOffset issuedAt, DateTimeOffset expiresAt)
        {
            AccessToken = accessToken;
            IssuedAt = issuedAt;
            ExpiresAt = expiresAt;
        }

        internal string AccessToken { get; }

        internal DateTimeOffset IssuedAt { get; }

        internal DateTimeOffset ExpiresAt { get; }

        internal bool IsReusable(DateTimeOffset now)
        {
            TimeSpan ttl = ExpiresAt - IssuedAt;
            TimeSpan refreshBuffer = TimeSpan.FromTicks(Math.Min(MaxTokenRefreshBuffer.Ticks, ttl.Ticks / 2));
            return ExpiresAt - now > refreshBuffer;
        }
    }
}
