using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using Verifiabl.Transport;
using Xunit;

namespace Verifiabl.Testing;

/// <summary>
/// Token-endpoint retries in the shared transport. Each package's test project
/// compiles this file, so it runs against that package's copy.
/// </summary>
public class TokenRetryTests
{
    private const string ApiUrl = "https://api.example.test";
    private const string TokenUrl = "https://auth.example.test/oauth/token";
    private const string Path = "/v1/things";

    [Fact]
    public async Task RetriesA503FromTheTokenEndpoint()
    {
        var token = new TokenSequence(() => Status(HttpStatusCode.ServiceUnavailable));
        (ApiTransport transport, FakeHttpHandler handler, List<TimeSpan> delays) = Create(token);

        ApiResponse response = await PostAsync(transport);

        Assert.Equal(200, response.Status);
        Assert.Equal(2, handler.TokenRequests.Count());
        Assert.Single(delays);
        Assert.Single(handler.ApiRequests);
    }

    [Fact]
    public async Task HonoursRetryAfterOnA429FromTheTokenEndpoint()
    {
        var token = new TokenSequence(() => Status((HttpStatusCode)429, retryAfterSeconds: 3));
        (ApiTransport transport, _, List<TimeSpan> delays) = Create(token);

        await PostAsync(transport);

        Assert.Equal([TimeSpan.FromSeconds(3)], delays);
    }

    [Fact]
    public async Task RetriesANetworkFaultOnTheTokenEndpoint()
    {
        var token = new TokenSequence(() => throw new HttpRequestException("connection reset"));
        (ApiTransport transport, FakeHttpHandler handler, _) = Create(token);

        ApiResponse response = await PostAsync(transport);

        Assert.Equal(200, response.Status);
        Assert.Equal(2, handler.TokenRequests.Count());
    }

    [Fact]
    public async Task FailsAtOnceWithTheTokenErrorWhenRetryAfterWouldOutlastTheDeadline()
    {
        var token = new TokenSequence(Enumerable
            .Repeat<Func<HttpResponseMessage>>(() => Status(HttpStatusCode.ServiceUnavailable, retryAfterSeconds: 60), 3)
            .ToArray());
        (ApiTransport transport, FakeHttpHandler handler, List<TimeSpan> delays) =
            Create(token, timeout: TimeSpan.FromSeconds(30));

        AuthFailure failure = await Assert.ThrowsAsync<AuthFailure>(() => PostAsync(transport));

        Assert.Equal(503, failure.Status);
        Assert.Equal(TimeSpan.FromSeconds(60), failure.RetryAfter);
        Assert.Single(handler.TokenRequests);
        Assert.Empty(delays);
        Assert.Empty(handler.ApiRequests);
    }

    [Theory]
    [InlineData(400)]
    [InlineData(401)]
    [InlineData(403)]
    public async Task DoesNotRetryAClientErrorFromTheTokenEndpoint(int status)
    {
        var token = new TokenSequence(() => Status((HttpStatusCode)status));
        (ApiTransport transport, FakeHttpHandler handler, _) = Create(token);

        AuthFailure failure = await Assert.ThrowsAsync<AuthFailure>(() => PostAsync(transport));

        Assert.Equal(status, failure.Status);
        Assert.Single(handler.TokenRequests);
        Assert.Empty(handler.ApiRequests);
    }

    [Fact]
    public async Task DoesNotRetryAMalformedTokenResponse()
    {
        var token = new TokenSequence(() => FakeHttpHandler.Json(HttpStatusCode.OK, "not json"));
        (ApiTransport transport, FakeHttpHandler handler, _) = Create(token);

        AuthFailure failure = await Assert.ThrowsAsync<AuthFailure>(() => PostAsync(transport));

        Assert.Equal(200, failure.Status);
        Assert.Single(handler.TokenRequests);
    }

    [Fact]
    public async Task RetriesTokenFailuresForACallThatRetriesOnly429()
    {
        var token = new TokenSequence(() => Status(HttpStatusCode.ServiceUnavailable));
        (ApiTransport transport, FakeHttpHandler handler, _) = Create(token);

        ApiResponse response = await PostAsync(transport, idempotent: false);

        Assert.Equal(200, response.Status);
        Assert.Equal(2, handler.TokenRequests.Count());
    }

    [Fact]
    public async Task CountsTokenRetriesAgainstMaxRetries()
    {
        var token = new TokenSequence(() => Status(HttpStatusCode.ServiceUnavailable));
        (ApiTransport transport, FakeHttpHandler handler, _) =
            Create(token, api: () => Status(HttpStatusCode.ServiceUnavailable), maxRetries: 2);

        ApiResponse response = await PostAsync(transport);

        Assert.Equal(503, response.Status);
        Assert.Equal(2, handler.TokenRequests.Count());
        Assert.Equal(2, handler.ApiRequests.Count());
    }

    [Fact]
    public async Task EndsWithTheLastTokenErrorWhenMaxRetriesIsSpent()
    {
        var token = new TokenSequence(Enumerable
            .Repeat<Func<HttpResponseMessage>>(() => Status(HttpStatusCode.ServiceUnavailable), 3)
            .ToArray());
        (ApiTransport transport, FakeHttpHandler handler, _) = Create(token, maxRetries: 2);

        AuthFailure failure = await Assert.ThrowsAsync<AuthFailure>(() => PostAsync(transport));

        Assert.Equal(503, failure.Status);
        Assert.Equal(3, handler.TokenRequests.Count());
        Assert.Empty(handler.ApiRequests);
    }

    [Fact]
    public async Task ConcurrentCallsWaitOnOneRetryingTokenRequest()
    {
        var token = new TokenSequence(() => Status(HttpStatusCode.ServiceUnavailable));
        var firstDelayStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDelay = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        (ApiTransport transport, FakeHttpHandler handler, _) = Create(token);
        transport.DelayAsync = (_, _) =>
        {
            firstDelayStarted.TrySetResult(true);
            return releaseDelay.Task;
        };

        Task<ApiResponse> first = PostAsync(transport);
        await firstDelayStarted.Task;
        Task<ApiResponse>[] waiting = [PostAsync(transport), PostAsync(transport)];
        releaseDelay.SetResult(true);
        await Task.WhenAll(waiting.Append(first));

        Assert.Equal(2, handler.TokenRequests.Count());
        Assert.Equal(3, handler.ApiRequests.Count());
    }

    [Fact]
    public async Task ConcurrentCallsShareTheRetryingTokenRequestsError()
    {
        var token = new TokenSequence(Enumerable
            .Repeat<Func<HttpResponseMessage>>(() => Status(HttpStatusCode.ServiceUnavailable), 10)
            .ToArray());
        var firstDelayStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDelay = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        (ApiTransport transport, FakeHttpHandler handler, _) = Create(token, maxRetries: 1);
        transport.DelayAsync = (_, _) =>
        {
            firstDelayStarted.TrySetResult(true);
            return releaseDelay.Task;
        };

        Task<ApiResponse> first = PostAsync(transport);
        await firstDelayStarted.Task;
        Task<ApiResponse>[] waiting = [PostAsync(transport), PostAsync(transport)];
        releaseDelay.SetResult(true);

        foreach (Task<ApiResponse> call in waiting.Append(first))
        {
            AuthFailure failure = await Assert.ThrowsAsync<AuthFailure>(() => call);
            Assert.Equal(503, failure.Status);
        }

        Assert.Equal(2, handler.TokenRequests.Count());
    }

    [Fact]
    public async Task CallsWithStaggeredDeadlinesShareOneHungTokenRequest()
    {
        var endpoint = new HungTokenEndpoint();
        (ApiTransport transport, FakeHttpHandler handler) =
            Create(endpoint, timeout: TimeSpan.FromMilliseconds(300), bound: TimeSpan.FromSeconds(30));

        var calls = new List<Task<ApiResponse>>();
        for (int i = 0; i < 4; i++)
        {
            calls.Add(PostAsync(transport));
            await Task.Delay(TimeSpan.FromMilliseconds(100));
        }

        foreach (Task<ApiResponse> call in calls)
        {
            await Assert.ThrowsAsync<TimeoutException>(() => call);
        }

        Assert.Single(handler.TokenRequests);
        Assert.False(endpoint.Cancelled.Task.IsCompleted);
        endpoint.Release();
    }

    [Fact]
    public async Task ATokenThatArrivesAfterItsStarterTimedOutServesTheCallsStillWaiting()
    {
        var endpoint = new HungTokenEndpoint();
        (ApiTransport transport, FakeHttpHandler handler) =
            Create(endpoint, timeout: TimeSpan.FromSeconds(1), bound: TimeSpan.FromSeconds(30));

        Task<ApiResponse> starter = PostAsync(transport);
        await endpoint.Started.Task;
        await Task.Delay(TimeSpan.FromMilliseconds(500));
        Task<ApiResponse> waiter = PostAsync(transport);
        await Assert.ThrowsAsync<TimeoutException>(() => starter);
        endpoint.Release();

        ApiResponse response = await waiter;

        Assert.Equal(200, response.Status);
        Assert.Single(handler.TokenRequests);
    }

    [Fact]
    public async Task CancellingTheStartingCallEndsOnlyThatCall()
    {
        var endpoint = new HungTokenEndpoint();
        (ApiTransport transport, FakeHttpHandler handler) =
            Create(endpoint, timeout: TimeSpan.FromSeconds(30), bound: TimeSpan.FromSeconds(30));
        using var cancellation = new CancellationTokenSource();

        Task<ApiResponse> starter = PostAsync(transport, cancellationToken: cancellation.Token);
        await endpoint.Started.Task;
        Task<ApiResponse> waiter = PostAsync(transport);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => starter);
        Assert.False(waiter.IsCompleted);
        endpoint.Release();

        ApiResponse response = await waiter;

        Assert.Equal(200, response.Status);
        Assert.Single(handler.TokenRequests);
    }

    [Fact]
    public async Task ACallCancelledBeforeItStartsSendsNoTokenRequest()
    {
        var token = new TokenSequence();
        (ApiTransport transport, FakeHttpHandler handler, _) = Create(token);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => PostAsync(transport, cancellationToken: cancellation.Token));

        Assert.Empty(handler.TokenRequests);
    }

    [Fact]
    public async Task EndsAHungTokenRequestAtItsOwnBound()
    {
        var endpoint = new HungTokenEndpoint();
        (ApiTransport transport, FakeHttpHandler handler) =
            Create(endpoint, timeout: TimeSpan.FromSeconds(30), bound: TimeSpan.FromMilliseconds(200));

        Task<ApiResponse> first = PostAsync(transport);
        await endpoint.Started.Task;
        Task<ApiResponse> second = PostAsync(transport);

        foreach (Task<ApiResponse> call in new[] { first, second })
        {
            AuthFailure failure = await Assert.ThrowsAsync<AuthFailure>(() => call);
            Assert.Null(failure.Status);
        }

        Assert.True(endpoint.Cancelled.Task.IsCompleted);
        ApiResponse response = await PostAsync(transport);
        Assert.Equal(200, response.Status);
        Assert.Equal(2, handler.TokenRequests.Count());
    }

    [Fact]
    public async Task ACallThatRejectsANewlyCachedTokenRequestsAnother()
    {
        int tokens = 0;
        var handler = new FakeHttpHandler
        {
            Responder = (request, _, _) => Task.FromResult(request.RequestUri!.AbsoluteUri == TokenUrl
                ? FakeHttpHandler.Token($"token-{Interlocked.Increment(ref tokens)}")
                : FakeHttpHandler.Json(
                    request.Headers.Authorization?.Parameter == "token-1" ? HttpStatusCode.Unauthorized : HttpStatusCode.OK,
                    "{}")),
        };
        ApiTransport transport = Create(handler);
        Task<ApiResponse>? rejecting = null;
        transport.TokenPublished = () =>
        {
            if (rejecting is not null)
            {
                return;
            }

            // Once the token is cached, and before the shared request's task
            // completes, a call uses the token, gets a 401 and asks for another.
            // It must start a new request, not join that task.
            rejecting = Task.Run(() => PostAsync(transport));
            ((IAsyncResult)rejecting).AsyncWaitHandle.WaitOne(TimeSpan.FromSeconds(2));
        };

        await PostAsync(transport);
        ApiResponse response = await rejecting!;

        Assert.Equal(200, response.Status);
        Assert.Equal(2, handler.TokenRequests.Count());
    }

    [Fact]
    public async Task SkipsATokenRetryWhoseWaitWouldOutlastTheRequestsBound()
    {
        var token = new TokenSequence(() => Status(HttpStatusCode.ServiceUnavailable, retryAfterSeconds: 15));
        (ApiTransport transport, FakeHttpHandler handler, List<TimeSpan> delays) = Create(token);

        AuthFailure failure = await Assert.ThrowsAsync<AuthFailure>(() => PostAsync(transport));

        Assert.Equal(503, failure.Status);
        Assert.Single(handler.TokenRequests);
        Assert.Empty(delays);
    }

    private static (ApiTransport Transport, FakeHttpHandler Handler, List<TimeSpan> Delays) Create(
        TokenSequence token,
        Func<HttpResponseMessage>? api = null,
        int maxRetries = 2,
        TimeSpan? timeout = null)
    {
        var handler = new FakeHttpHandler
        {
            Responder = (request, _, _) => Task.FromResult(request.RequestUri!.AbsoluteUri == TokenUrl
                ? token.Next()
                : (api ?? (() => FakeHttpHandler.Json(HttpStatusCode.OK, "{}")))()),
        };
        var settings = new TransportSettings(
            ApiUrl,
            TokenUrl,
            "client-id",
            "client-secret",
            "verifiabl:test",
            timeout ?? TimeSpan.FromSeconds(30),
            maxRetries,
            new HttpClient(handler),
            "transport-test");
        var delays = new List<TimeSpan>();
        var transport = new ApiTransport(settings, new Errors())
        {
            DelayAsync = (delay, _) =>
            {
                lock (delays)
                {
                    delays.Add(delay);
                }

                return Task.CompletedTask;
            },
        };
        return (transport, handler, delays);
    }

    private static (ApiTransport Transport, FakeHttpHandler Handler) Create(
        HungTokenEndpoint endpoint,
        TimeSpan timeout,
        TimeSpan bound)
    {
        var handler = new FakeHttpHandler
        {
            Responder = (request, _, cancellationToken) => request.RequestUri!.AbsoluteUri == TokenUrl
                ? endpoint.RespondAsync(cancellationToken)
                : Task.FromResult(FakeHttpHandler.Json(HttpStatusCode.OK, "{}")),
        };
        var settings = new TransportSettings(
            ApiUrl,
            TokenUrl,
            "client-id",
            "client-secret",
            "verifiabl:test",
            timeout,
            maxRetries: 2,
            new HttpClient(handler),
            "transport-test");
        var transport = new ApiTransport(settings, new Errors())
        {
            TokenRequestTimeout = bound,
        };
        return (transport, handler);
    }

    private static ApiTransport Create(FakeHttpHandler handler)
    {
        var settings = new TransportSettings(
            ApiUrl,
            TokenUrl,
            "client-id",
            "client-secret",
            "verifiabl:test",
            TimeSpan.FromSeconds(30),
            maxRetries: 2,
            new HttpClient(handler),
            "transport-test");
        return new ApiTransport(settings, new Errors());
    }

    private static Task<ApiResponse> PostAsync(
        ApiTransport transport,
        bool idempotent = true,
        CancellationToken cancellationToken = default) =>
        transport.PostAsync(Path, new JsonObject { ["value"] = 1 }, "key-1", idempotent, cancellationToken);

    private static HttpResponseMessage Status(HttpStatusCode status, int? retryAfterSeconds = null)
    {
        HttpResponseMessage response = FakeHttpHandler.Json(status, "{}");
        if (retryAfterSeconds is int seconds)
        {
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(seconds));
        }

        return response;
    }

    /// <summary>Answers each token request with the next outcome, then with a fresh token.</summary>
    private sealed class TokenSequence
    {
        private readonly Func<HttpResponseMessage>[] _outcomes;
        private int _index;

        internal TokenSequence(params Func<HttpResponseMessage>[] outcomes)
        {
            _outcomes = outcomes;
        }

        internal HttpResponseMessage Next()
        {
            int index = Interlocked.Increment(ref _index) - 1;
            return index < _outcomes.Length ? _outcomes[index]() : FakeHttpHandler.Token();
        }
    }

    private sealed class HungTokenEndpoint
    {
        private readonly TaskCompletionSource<bool> _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _requests;

        internal TaskCompletionSource<bool> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource<bool> Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal void Release() => _release.TrySetResult(true);

        internal async Task<HttpResponseMessage> RespondAsync(CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _requests) > 1)
            {
                return FakeHttpHandler.Token();
            }

            Started.TrySetResult(true);
            Task cancelled = Task.Delay(System.Threading.Timeout.Infinite, cancellationToken);
            if (await Task.WhenAny(_release.Task, cancelled).ConfigureAwait(false) != _release.Task)
            {
                Cancelled.TrySetResult(true);
                cancellationToken.ThrowIfCancellationRequested();
            }

            return FakeHttpHandler.Token();
        }
    }

    private sealed class AuthFailure : Exception
    {
        internal AuthFailure(string message, int? status, TimeSpan? retryAfter, Exception? innerException)
            : base(message, innerException)
        {
            Status = status;
            RetryAfter = retryAfter;
        }

        internal int? Status { get; }

        internal TimeSpan? RetryAfter { get; }
    }

    private sealed class Errors : ITransportErrors
    {
        public Exception Transport(string message, Exception? innerException, int? status, string? requestId, bool isRetryable) =>
            new HttpRequestException(message, innerException);

        public Exception Timeout(string path, TimeSpan timeout) => new TimeoutException(path);

        public Exception Auth(string message, int? status, TimeSpan? retryAfter, Exception? innerException) =>
            new AuthFailure(message, status, retryAfter, innerException);
    }
}
