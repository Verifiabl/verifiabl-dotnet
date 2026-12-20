using System.Net.Http;
using Verifiabl.Client;
using Xunit;

namespace Verifiabl.Tests;

public class ClientConstructionTests
{
    [Fact]
    public void RequiresAuth()
    {
        var exception = Assert.Throws<ArgumentException>(
            () => new VerifiablClient(new VerifiablClientOptions()));

        Assert.Contains("Auth is required", exception.Message);
    }

    [Theory]
    [InlineData("", "secret")]
    [InlineData("id", "")]
    [InlineData("  ", "secret")]
    public void RequiresClientIdAndClientSecret(string clientId, string clientSecret)
    {
        Assert.Throws<ArgumentException>(
            () => VerifiablAuth.ClientCredentials(clientId, clientSecret));
    }

    [Theory]
    [InlineData("http://register.example.com", UriKind.Absolute)]
    [InlineData("relative/path", UriKind.Relative)]
    public void RejectsInvalidIssuerBaseUrlsWithOptionsParameterName(string url, UriKind kind)
    {
        var exception = Assert.Throws<ArgumentException>(() => new VerifiablClient(new VerifiablClientOptions
        {
            Auth = VerifiablAuth.ClientCredentials("client-id", "client-secret"),
            IssuerBaseUrl = new Uri(url, kind),
        }));

        Assert.Equal("options.IssuerBaseUrl", exception.ParamName);
    }

    [Fact]
    public void AllowsHttpForLoopbackIssuerDevelopment()
    {
        var client = new VerifiablClient(new VerifiablClientOptions
        {
            Auth = VerifiablAuth.ClientCredentials("client-id", "client-secret"),
            IssuerBaseUrl = new Uri("http://localhost:8080"),
        });

        Assert.NotNull(client);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void RejectsNonPositiveTimeouts(int seconds)
    {
        Assert.Throws<ArgumentException>(() => new VerifiablClient(new VerifiablClientOptions
        {
            Auth = VerifiablAuth.ClientCredentials("client-id", "client-secret"),
            Timeout = TimeSpan.FromSeconds(seconds),
        }));
    }

    [Fact]
    public void RejectsTokenUrlsOutsideVerifiablAuthHosts()
    {
        Assert.Throws<ArgumentException>(() => new VerifiablClient(new VerifiablClientOptions
        {
            Auth = VerifiablAuth.ClientCredentials(
                "id",
                "secret",
                new Uri("https://auth.attacker.example.com/oauth/token")),
        }));
    }

    [Theory]
    [InlineData("https://auth.staging.verifiabl.io/oauth/token")]
    [InlineData("https://token.staging.verifiabl.io/oauth/token")]
    [InlineData("https://auth.agent1.vf.localhost/oauth/token")]
    [InlineData("http://auth.localhost/oauth/token")]
    public void AllowsStagingAndLocalhostTokenUrls(string tokenUrl)
    {
        var client = new VerifiablClient(new VerifiablClientOptions
        {
            Auth = VerifiablAuth.ClientCredentials("id", "secret", new Uri(tokenUrl)),
        });

        Assert.NotNull(client);
    }

    [Theory]
    [InlineData("http://auth.staging.verifiabl.io/oauth/token")]
    [InlineData("https://auth.staging.verifiabl.io.example/oauth/token")]
    [InlineData("https://token.staging.verifiabl.io.example/oauth/token")]
    [InlineData("https://localhost.example/oauth/token")]
    [InlineData("https://evillocalhost/oauth/token")]
    public void RejectsLookalikeTokenHosts(string tokenUrl)
    {
        Assert.Throws<ArgumentException>(() => new VerifiablClient(new VerifiablClientOptions
        {
            Auth = VerifiablAuth.ClientCredentials("id", "secret", new Uri(tokenUrl)),
        }));
    }

    [Fact]
    public void AllowsLoopbackTokenUrlsForDevelopment()
    {
        var client = new VerifiablClient(new VerifiablClientOptions
        {
            Auth = VerifiablAuth.ClientCredentials(
                "id",
                "secret",
                new Uri("http://127.0.0.1:9000/oauth/token")),
        });

        Assert.NotNull(client);
    }

    [Fact]
    public void TrimsCredentials()
    {
        // Trimming guards against stray whitespace from environment variables.
        var auth = (VerifiablAuth.ClientCredentialsAuth)VerifiablAuth.ClientCredentials(
            "  id  ",
            " secret \n");

        Assert.Equal("id", auth.ClientId);
        Assert.Equal("secret", auth.ClientSecret);
    }
}
