using System.Net;
using System.Net.Http;
using Xunit;

namespace Verifiabl.Verifier.Tests;

public class TransportSafetyTests
{
    private const string Barcode = "https://v.sandbox.verifiabl.io/v/n5waC35dPCoRtMXW5_gJqw#2.JVSWY3DPO5XXE3DE";
    private const string EmployeeName = "Taylor Nguyen";

    private const string VerifiedJson = """
        {
          "verified": true,
          "verifiabl_reference": "n5waC35dPCoRtMXW5_gJqw",
          "employee": { "employee_name": "Taylor Nguyen" },
          "payslip": { "schema": "au.payslip.v2", "issued_at": "2026-04-04T00:00:00.000Z", "payslip_non_pii": {} },
          "decrypted_at": "2026-06-09T09:10:11.123Z"
        }
        """;

    private static VerifierClient Client(FakeHttpHandler handler) =>
        new(new VerifierClientOptions
        {
            Auth = VerifierAuth.ClientCredentials("verifier-client", "verifier-secret"),
            Environment = VerifierEnvironment.Sandbox,
            HttpClient = new HttpClient(handler),
        })
        {
            DelayAsync = (_, _) => Task.CompletedTask,
        };

    private static bool IsTokenRequest(HttpRequestMessage request) =>
        request.RequestUri!.AbsolutePath.Contains("oauth");

    // The handler hands each response to HttpClient, which disposes it.
    private static HttpResponseMessage FaultingResponse() =>
        new(HttpStatusCode.OK) { Content = new FaultingContent() };

    private static HttpResponseMessage HtmlResponse(HttpStatusCode status, string charset)
    {
        var content = new ByteArrayContent("<html>busy</html>"u8.ToArray());
        content.Headers.TryAddWithoutValidation("Content-Type", $"text/html; charset={charset}");
        return new HttpResponseMessage(status) { Content = content };
    }

    [Fact]
    public async Task ABodyReadFaultIsRetried()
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
                    : FakeHttpHandler.Json(HttpStatusCode.OK, VerifiedJson));
            },
        };

        await Client(handler).VerifyAsync(new VerificationRequest(Barcode));

        Assert.Equal(2, apiCalls);
        Assert.Single(handler.ApiRequests.Select(request => request.IdempotencyKey).Distinct());
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "not-an-encoding")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "not-an-encoding")]
    [InlineData(HttpStatusCode.Unauthorized, "windows-1252")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "windows-1252")]
    public async Task AnUnavailableCharsetStillRefreshesOrRetries(HttpStatusCode firstStatus, string charset)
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
                    ? HtmlResponse(firstStatus, charset)
                    : FakeHttpHandler.Json(HttpStatusCode.OK, VerifiedJson));
            },
        };

        await Client(handler).VerifyAsync(new VerificationRequest(Barcode));

        Assert.Equal(2, apiCalls);
    }

    [Fact]
    public async Task InvalidJsonKeepsTheBodyOutOfTheError()
    {
        var handler = new FakeHttpHandler
        {
            Responder = (request, _, _) => Task.FromResult(IsTokenRequest(request)
                ? FakeHttpHandler.Token()
                : FakeHttpHandler.Json(HttpStatusCode.OK, $$"""{"employee":{"employee_name":"{{EmployeeName}}" """)),
        };

        VerifierTransportException error = await Assert.ThrowsAsync<VerifierTransportException>(
            () => Client(handler).VerifyAsync(new VerificationRequest(Barcode)));

        Assert.Null(error.InnerException);
        Assert.DoesNotContain("Taylor", error.ToString());
    }

    [Theory]
    [InlineData("leaked-token\r\nX-Injected: 1")]
    [InlineData("leaked token")]
    [InlineData("leaked-tokené")]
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
                : FakeHttpHandler.Json(HttpStatusCode.OK, VerifiedJson)),
        };

        VerifierAuthException error = await Assert.ThrowsAsync<VerifierAuthException>(
            () => Client(handler).VerifyAsync(new VerificationRequest(Barcode)));

        Assert.DoesNotContain("leaked", error.ToString());
        Assert.Empty(handler.ApiRequests);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("\"token\"")]
    public async Task ATokenResponseThatIsNotAnObjectIsAnAuthError(string body)
    {
        var handler = new FakeHttpHandler
        {
            Responder = (_, _, _) => Task.FromResult(FakeHttpHandler.Json(HttpStatusCode.OK, body)),
        };

        await Assert.ThrowsAsync<VerifierAuthException>(
            () => Client(handler).VerifyAsync(new VerificationRequest(Barcode)));
    }

    [Fact]
    public void UrlsWithCredentialsAreRejected()
    {
        ArgumentException baseUrl = Assert.Throws<ArgumentException>(() => new VerifierClient(new VerifierClientOptions
        {
            Auth = VerifierAuth.ClientCredentials("id", "secret"),
            VerifierBaseUrl = new Uri("https://user:url-secret@verify.example.com"),
        }));
        ArgumentException tokenUrl = Assert.Throws<ArgumentException>(() => new VerifierClient(new VerifierClientOptions
        {
            Auth = VerifierAuth.ClientCredentials("id", "secret", new Uri("https://user:url-secret@auth.verifiabl.io/oauth/token")),
        }));

        Assert.DoesNotContain("url-secret", baseUrl.ToString());
        Assert.DoesNotContain("url-secret", tokenUrl.ToString());
    }
}
