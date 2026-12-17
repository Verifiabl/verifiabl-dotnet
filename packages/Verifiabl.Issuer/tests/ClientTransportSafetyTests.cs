using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using Verifiabl.Client;
using Xunit;

namespace Verifiabl.Tests;

public class ClientTransportSafetyTests
{
    private const string Reference = "u0FE9WLIS7GYKQnpJPygBw";

    private static RegisterNonPiiRequest ValidRequest() => new()
    {
        Schema = PayslipSchemas.AustralianV2,
        IssuedAt = new DateTimeOffset(2026, 5, 31, 1, 2, 3, TimeSpan.Zero),
        PayslipNonPii = TestPayslips.Australian(),
        EncryptionMetadata = new EncryptionMetadata
        {
            Iv = new byte[12],
            Tag = new byte[16],
        },
    };

    private static string RegistrationJson => $"{{\"verifiabl_reference\":\"{Reference}\"}}";

    private static VerifiablClient Client(FakeHttpHandler handler) =>
        new(new VerifiablClientOptions
        {
            Auth = VerifiablAuth.ClientCredentials("client-id", "client-secret"),
            HttpClient = new HttpClient(handler),
        })
        {
            DelayAsync = (_, _) => Task.CompletedTask,
        };

    private static bool IsTokenRequest(HttpRequestMessage request) =>
        request.RequestUri!.Host.StartsWith("auth.", StringComparison.Ordinal);

    // The handler hands the response to HttpClient, which disposes it.
    private static HttpResponseMessage FaultingResponse() =>
        new(HttpStatusCode.OK) { Content = new FaultingContent() };

    [Fact]
    public async Task ABodyReadFaultIsRetriedForAnIdempotentCall()
    {
        int apiCalls = 0;
        var handler = new FakeHttpHandler
        {
            Responder = (request, _, _) =>
            {
                if (IsTokenRequest(request))
                {
                    return Task.FromResult(FakeHttpHandler.Token());
                }

                return Task.FromResult(apiCalls++ == 0
                    ? FaultingResponse()
                    : FakeHttpHandler.Json(HttpStatusCode.OK, RegistrationJson));
            },
        };

        RegisterNonPiiResponse response = await Client(handler).RegisterNonPiiAsync(ValidRequest());

        Assert.Equal(Reference, response.VerifiablReference);
        Assert.Equal(2, apiCalls);
    }

    [Fact]
    public async Task InvalidJsonKeepsTheBodyOutOfTheError()
    {
        var handler = new FakeHttpHandler
        {
            Responder = (request, _, _) => Task.FromResult(IsTokenRequest(request)
                ? FakeHttpHandler.Token()
                : FakeHttpHandler.Json(HttpStatusCode.OK, """{"verifiabl_reference":"body-marker" """)),
        };

        VerifiablTransportException error = await Assert.ThrowsAsync<VerifiablTransportException>(
            () => Client(handler).RegisterNonPiiAsync(ValidRequest()));

        Assert.Null(error.InnerException);
        Assert.DoesNotContain("body-marker", error.ToString());
    }

    [Theory]
    [InlineData("leaked-token\r\nX-Injected: 1")]
    [InlineData("leaked token")]
    public async Task AHeaderUnsafeTokenIsAMalformedTokenResponse(string token)
    {
        var handler = new FakeHttpHandler
        {
            Responder = (request, _, _) => Task.FromResult(IsTokenRequest(request)
                ? FakeHttpHandler.Json(
                    HttpStatusCode.OK,
                    System.Text.Json.JsonSerializer.Serialize(new
                    {
                        access_token = token,
                        token_type = "Bearer",
                        expires_in = 3600,
                    }))
                : FakeHttpHandler.Json(HttpStatusCode.OK, RegistrationJson)),
        };

        VerifiablAuthException error = await Assert.ThrowsAsync<VerifiablAuthException>(
            () => Client(handler).RegisterNonPiiAsync(ValidRequest()));

        Assert.DoesNotContain("leaked", error.ToString());
        Assert.Empty(handler.ApiRequests);
    }

    [Fact]
    public async Task ATokenFailureReportsItsRetryAfter()
    {
        var handler = new FakeHttpHandler
        {
            Responder = (_, _, _) =>
            {
                HttpResponseMessage response = FakeHttpHandler.Json(HttpStatusCode.ServiceUnavailable, "{}");
                response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(60));
                return Task.FromResult(response);
            },
        };

        VerifiablAuthException error = await Assert.ThrowsAsync<VerifiablAuthException>(
            () => Client(handler).RegisterNonPiiAsync(ValidRequest()));

        Assert.Equal(503, error.Status);
        Assert.Equal(TimeSpan.FromSeconds(60), error.RetryAfter);
    }

    [Fact]
    public void UrlsWithCredentialsAreRejected()
    {
        ArgumentException baseUrl = Assert.Throws<ArgumentException>(() => new VerifiablClient(new VerifiablClientOptions
        {
            Auth = VerifiablAuth.ClientCredentials("id", "secret"),
            IssuerBaseUrl = new Uri("https://user:url-secret@issuer.example.com"),
        }));
        ArgumentException tokenUrl = Assert.Throws<ArgumentException>(() => new VerifiablClient(new VerifiablClientOptions
        {
            Auth = VerifiablAuth.ClientCredentials("id", "secret", new Uri("https://user:url-secret@auth.verifiabl.io/oauth/token")),
        }));

        Assert.DoesNotContain("url-secret", baseUrl.ToString());
        Assert.DoesNotContain("url-secret", tokenUrl.ToString());
    }
}
