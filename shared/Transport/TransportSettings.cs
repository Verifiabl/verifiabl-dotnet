using System.Net.Http;

namespace Verifiabl.Transport;

/// <summary>
/// What a package's client gives <see cref="ApiTransport"/>: validated URLs,
/// OAuth client credentials and the call limits.
/// </summary>
internal sealed class TransportSettings
{
    internal TransportSettings(
        string baseUrl,
        string tokenUrl,
        string clientId,
        string clientSecret,
        string scope,
        TimeSpan timeout,
        int maxRetries,
        HttpClient? httpClient,
        string userAgent)
    {
        BaseUrl = baseUrl;
        TokenUrl = tokenUrl;
        ClientId = clientId;
        ClientSecret = clientSecret;
        Scope = scope;
        Timeout = timeout;
        MaxRetries = maxRetries;
        HttpClient = httpClient;
        UserAgent = userAgent;
    }

    /// <summary>The API origin, from <see cref="TransportUrls.ValidateBaseUrl"/>. It is also the token audience.</summary>
    internal string BaseUrl { get; }

    /// <summary>The OAuth token URL, from <see cref="TransportUrls.ValidateTokenUrl"/>.</summary>
    internal string TokenUrl { get; }

    internal string ClientId { get; }

    internal string ClientSecret { get; }

    internal string Scope { get; }

    /// <summary>The deadline for a whole call, including token requests and retries.</summary>
    internal TimeSpan Timeout { get; }

    internal int MaxRetries { get; }

    /// <summary>The caller's client, or null for the package's shared client.</summary>
    internal HttpClient? HttpClient { get; }

    internal string UserAgent { get; }

    /// <summary>Optional request, response and error callbacks. Their exceptions are ignored.</summary>
    internal ITransportObserver? Observer { get; set; }

    /// <summary>Validate the limits shared by every client's options.</summary>
    internal static void ValidateLimits(TimeSpan timeout, int maxRetries, string timeoutParamName, string maxRetriesParamName)
    {
        if (timeout <= TimeSpan.Zero)
        {
            throw new ArgumentException("Timeout must be positive.", timeoutParamName);
        }

        if (maxRetries < 0)
        {
            throw new ArgumentException("MaxRetries must not be negative.", maxRetriesParamName);
        }
    }
}
