using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Verifiabl.Transport;
using Xunit;

namespace Verifiabl.Testing;

/// <summary>
/// Runs every case in the shared transport fault fixture against this
/// package's copy of the transport.
/// </summary>
public class TransportFaultCaseTests
{
    private const string ApiUrl = "https://api.example.test";
    private const string TokenUrl = "https://auth.example.test/oauth/token";
    private const string ApiPath = "/v1/things";
    private const string BearerPrefix = "Bearer ";

    [TransportFaultCaseTheory]
    [TransportFaultCaseNames]
    public async Task Case(string name)
    {
        TransportFaultCase faultCase = TransportFaultCases.Find(name);
        if (faultCase.Construct is not null)
        {
            AssertConstructionFails(faultCase);
            return;
        }

        CaseRun run = await CaseRun.ExecuteAsync(faultCase);

        AssertOutcome(faultCase.Expect, run);
        AssertRetryAfter(faultCase.Expect, run);
        AssertCounts(faultCase, run);
    }

    private static void AssertConstructionFails(TransportFaultCase faultCase)
    {
        ArgumentException error = Assert.ThrowsAny<ArgumentException>(() => ValidateSettings(faultCase));
        Assert.Equal("invalidSettings", Outcome(faultCase.Expect));
        AssertAbsent(faultCase.Expect, error);
    }

    private static void ValidateSettings(TransportFaultCase faultCase)
    {
        foreach (KeyValuePair<string, JsonNode?> setting in faultCase.Construct!)
        {
            switch (setting.Key)
            {
                case "baseUrl":
                    TransportUrls.ValidateBaseUrl(new Uri(setting.Value!.GetValue<string>()), "baseUrl", "baseUrl");
                    break;
                case "tokenUrl":
                    TransportUrls.ValidateTokenUrl(new Uri(setting.Value!.GetValue<string>()));
                    break;
                case "timeoutMs":
                    TimeSpan timeout = TimeSpan.FromMilliseconds(setting.Value!.GetValue<double>());
                    TransportSettings.ValidateLimits(timeout, faultCase.MaxRetries, "timeout", "maxRetries");
                    break;
                case "maxRetries":
                    TransportSettings.ValidateLimits(faultCase.Timeout, setting.Value!.GetValue<int>(), "timeout", "maxRetries");
                    break;
                default:
                    throw new InvalidOperationException($"The runner does not support the construct setting {setting.Key}.");
            }
        }
    }

    private static void AssertOutcome(JsonObject expect, CaseRun run)
    {
        switch (Outcome(expect))
        {
            case "response":
                Assert.True(run.Error is null, $"Expected a response, but the call threw {run.Error}");
                Assert.Equal(expect["status"]!.GetValue<int>(), run.Response!.Status);
                break;
            case "error":
                AssertError(expect, run);
                break;
            case "unauthorized":
                Assert.True(
                    run.Response?.Status == 401 || (run.Error as AuthFailure)?.Status == 401,
                    $"Expected the API's 401, but got status {run.Response?.Status} or error {run.Error}");
                break;
            default:
                throw new InvalidOperationException($"The runner does not support the outcome {Outcome(expect)}.");
        }
    }

    private static void AssertError(JsonObject expect, CaseRun run)
    {
        Assert.True(run.Error is not null, $"Expected an error, but the call returned status {run.Response?.Status}");
        Assert.Equal(expect["error"]!.GetValue<string>(), run.ErrorKind);
        if (expect["errorStatus"] is JsonNode errorStatus)
        {
            Assert.Equal(errorStatus.GetValue<int>(), ((AuthFailure)run.Error!).Status);
        }

        AssertAbsent(expect, run.Error!);
    }

    private static void AssertRetryAfter(JsonObject expect, CaseRun run)
    {
        if (!expect.TryGetPropertyValue("retryAfterMs", out JsonNode? expected))
        {
            return;
        }

        TimeSpan? actual = run.Error is null ? run.Response!.RetryAfter : ((AuthFailure)run.Error).RetryAfter;
        Assert.Equal(expected?.GetValue<double>(), actual?.TotalMilliseconds);
    }

    private static void AssertCounts(TransportFaultCase faultCase, CaseRun run)
    {
        JsonObject expect = faultCase.Expect;
        IReadOnlyList<CapturedRequest> apiRequests = run.Handler.ApiRequests.ToList();
        AssertCount(expect, "apiRequests", apiRequests.Count);
        AssertCount(expect, "tokenRequests", run.Handler.TokenRequests.Count());
        AssertCount(expect, "delays", run.Delays.Count);

        if (expect["delaysMs"] is JsonArray delaysMs)
        {
            Assert.Equal(
                delaysMs.Select(delay => delay!.GetValue<double>()),
                run.Delays.Select(delay => delay.TotalMilliseconds));
        }

        if (expect["bearerTokens"] is JsonArray bearerTokens)
        {
            Assert.Equal(
                bearerTokens.Select(token => token!.GetValue<string>()),
                apiRequests.Select(request => BearerToken(request.Authorization)));
        }

        if (expect["sameIdempotencyKey"]?.GetValue<bool>() == true)
        {
            Assert.All(apiRequests, request => Assert.Equal(faultCase.IdempotencyKey, request.IdempotencyKey));
        }
    }

    private static void AssertCount(JsonObject expect, string name, int actual)
    {
        if (expect[name] is JsonNode expected)
        {
            Assert.True(expected.GetValue<int>() == actual, $"Expected {name} to be {expected}, but it was {actual}.");
        }
    }

    private static void AssertAbsent(JsonObject expect, Exception error)
    {
        if (expect["absent"] is not JsonArray absent)
        {
            return;
        }

        string exposed = ExposedText(error);
        foreach (string secret in absent.Select(value => value!.GetValue<string>()))
        {
            Assert.False(exposed.Contains(secret), $"The error exposes \"{secret}\".");
        }
    }

    private static string ExposedText(Exception error)
    {
        var text = new StringBuilder(error.ToString());
        for (Exception? current = error; current is not null; current = current.InnerException)
        {
            text.AppendLine(current.Message);
        }

        return text.ToString();
    }

    private static string Outcome(JsonObject expect) => expect["outcome"]!.GetValue<string>();

    private static string? BearerToken(string? authorization) =>
        authorization is not null && authorization.StartsWith(BearerPrefix, StringComparison.Ordinal)
            ? authorization.Substring(BearerPrefix.Length)
            : authorization;

    private sealed class CaseRun
    {
        private CaseRun(FakeHttpHandler handler)
        {
            Handler = handler;
        }

        internal FakeHttpHandler Handler { get; }

        internal List<TimeSpan> Delays { get; } = [];

        internal ApiResponse? Response { get; private set; }

        internal Exception? Error { get; private set; }

        internal string? ErrorKind { get; private set; }

        internal static async Task<CaseRun> ExecuteAsync(TransportFaultCase faultCase)
        {
            var token = new TokenEndpoint(faultCase.TokenSteps);
            var clock = new FakeClock();
            var api = new ApiEndpoint(faultCase.ApiSteps, faultCase.TokenAge, clock);
            var handler = new FakeHttpHandler
            {
                Responder = (request, _, _) => Task.FromResult(request.RequestUri!.AbsoluteUri == TokenUrl
                    ? token.Next()
                    : api.Next()),
            };
            var run = new CaseRun(handler);
            ApiTransport transport = run.CreateTransport(faultCase, clock);

            await run.CallAsync(transport, faultCase);
            if (faultCase.ParseBody && run.Response is { IsSuccess: true })
            {
                run.Parse(transport);
            }

            return run;
        }

        private ApiTransport CreateTransport(TransportFaultCase faultCase, FakeClock clock)
        {
            var settings = new TransportSettings(
                ApiUrl,
                TokenUrl,
                "client-id",
                "client-secret",
                "verifiabl:test",
                faultCase.Timeout,
                faultCase.MaxRetries,
                new HttpClient(Handler),
                "transport-fault-cases");
            return new ApiTransport(settings, new Errors())
            {
                UtcNow = () => clock.Now,
                DelayAsync = (delay, _) =>
                {
                    lock (Delays)
                    {
                        Delays.Add(delay);
                    }

                    return Task.CompletedTask;
                },
            };
        }

        private async Task CallAsync(ApiTransport transport, TransportFaultCase faultCase)
        {
            try
            {
                Response = await transport.PostAsync(
                    ApiPath,
                    new JsonObject { ["value"] = 1 },
                    faultCase.IdempotencyKey,
                    faultCase.Idempotent,
                    CancellationToken.None);
            }
            catch (AuthFailure error)
            {
                Fail(error, "auth");
            }
            catch (TimeoutException error)
            {
                Fail(error, "timeout");
            }
            catch (TransportFailure error)
            {
                Fail(error, "network");
            }
        }

        private void Parse(ApiTransport transport)
        {
            try
            {
                using JsonDocument document = transport.ParseSuccessBody(Response!);
            }
            catch (TransportFailure error)
            {
                Fail(error, "malformedBody");
            }
        }

        private void Fail(Exception error, string kind)
        {
            Error = error;
            ErrorKind = kind;
        }
    }

    private sealed class TokenEndpoint
    {
        private readonly IReadOnlyList<JsonObject> _steps;
        private int _requests;
        private int _issued;

        internal TokenEndpoint(IReadOnlyList<JsonObject> steps)
        {
            _steps = steps;
        }

        internal HttpResponseMessage Next()
        {
            int index = Interlocked.Increment(ref _requests) - 1;
            return index < _steps.Count
                ? Respond(_steps[index])
                : FakeHttpHandler.Token($"token-{Interlocked.Increment(ref _issued)}");
        }
    }

    private sealed class ApiEndpoint
    {
        private static readonly JsonObject DefaultStep = new() { ["status"] = 200, ["body"] = "{}" };

        private readonly IReadOnlyList<JsonObject> _steps;
        private readonly TimeSpan _tokenAge;
        private readonly FakeClock _clock;
        private int _requests;

        internal ApiEndpoint(IReadOnlyList<JsonObject> steps, TimeSpan tokenAge, FakeClock clock)
        {
            _steps = steps;
            _tokenAge = tokenAge;
            _clock = clock;
        }

        internal HttpResponseMessage Next()
        {
            _clock.Advance(_tokenAge);
            if (_steps.Count == 0)
            {
                return Respond(DefaultStep);
            }

            int index = Interlocked.Increment(ref _requests) - 1;
            return Respond(_steps[Math.Min(index, _steps.Count - 1)]);
        }
    }

    private sealed class FakeClock
    {
        private long _ticks = DateTimeOffset.UtcNow.UtcTicks;

        internal DateTimeOffset Now => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);

        internal void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }

    private static HttpResponseMessage Respond(JsonObject step)
    {
        string? fault = step["fault"]?.GetValue<string>();
        if (fault == "network")
        {
            throw new HttpRequestException("connection refused");
        }

        var response = new HttpResponseMessage((HttpStatusCode)step["status"]!.GetValue<int>())
        {
            Content = fault switch
            {
                null => new StringContent(step["body"]?.GetValue<string>() ?? string.Empty, Encoding.UTF8, "application/json"),
                "bodyReset" => new FaultingContent(),
                _ => throw new InvalidOperationException($"The runner does not support the fault {fault}."),
            },
        };
        if (step["headers"] is JsonObject headers)
        {
            foreach (KeyValuePair<string, JsonNode?> header in headers)
            {
                response.Headers.TryAddWithoutValidation(header.Key, header.Value!.GetValue<string>());
            }
        }

        return response;
    }

    private sealed class TransportFailure : Exception
    {
        internal TransportFailure(string message, Exception? innerException)
            : base(message, innerException)
        {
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
            new TransportFailure(message, innerException);

        public Exception Timeout(string path, TimeSpan timeout) => new TimeoutException(path);

        public Exception Auth(string message, int? status, TimeSpan? retryAfter, Exception? innerException) =>
            new AuthFailure(message, status, retryAfter, innerException);
    }
}
