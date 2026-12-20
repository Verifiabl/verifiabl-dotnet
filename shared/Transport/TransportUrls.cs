namespace Verifiabl.Transport;

/// <summary>Validates the API origin and OAuth token URL a client is given.</summary>
internal static class TransportUrls
{
    private static readonly string[] VerifiablAuthHosts =
    [
        "auth.verifiabl.io",
        "auth.sandbox.verifiabl.io",
        "auth.staging.verifiabl.io",
        "token.verifiabl.io",
        "token.sandbox.verifiabl.io",
        "token.staging.verifiabl.io",
    ];

    /// <summary>
    /// Return the origin of an https URL, or an http URL for localhost. URLs with
    /// credentials are rejected: the origin is the token audience and would
    /// carry them into requests and errors.
    /// </summary>
    internal static string ValidateBaseUrl(Uri url, string optionName, string paramName)
    {
        if (!url.IsAbsoluteUri
            || !(url.Scheme == Uri.UriSchemeHttps || (url.Scheme == Uri.UriSchemeHttp && IsLocalDevelopmentHost(url))))
        {
            throw new ArgumentException($"{optionName} must use https, or http for localhost.", paramName);
        }

        if (url.UserInfo.Length > 0)
        {
            throw new ArgumentException($"{optionName} must not contain credentials.", paramName);
        }

        return url.GetLeftPart(UriPartial.Authority);
    }

    /// <summary>Return a token URL on a Verifiabl auth host, or on localhost for development.</summary>
    internal static string ValidateTokenUrl(Uri url)
    {
        // Host/IsLoopback throw on a relative Uri, so check this first.
        if (!url.IsAbsoluteUri)
        {
            throw InvalidTokenUrl();
        }

        bool verifiablHost = url.Scheme == Uri.UriSchemeHttps && Array.IndexOf(VerifiablAuthHosts, url.Host) >= 0;
        bool loopbackDev = IsLocalDevelopmentHost(url) && (url.Scheme == Uri.UriSchemeHttp || url.Scheme == Uri.UriSchemeHttps);
        if (!verifiablHost && !loopbackDev)
        {
            throw InvalidTokenUrl();
        }

        if (url.UserInfo.Length > 0)
        {
            throw new ArgumentException("tokenUrl must not contain credentials.", "tokenUrl");
        }

        return url.AbsoluteUri;
    }

    // RFC 6761 reserves .localhost names for loopback, as local development proxies use them.
    private static bool IsLocalDevelopmentHost(Uri url) =>
        url.IsLoopback || url.Host.TrimEnd('.').EndsWith(".localhost", StringComparison.OrdinalIgnoreCase);

    private static ArgumentException InvalidTokenUrl() => new(
        "tokenUrl must use a Verifiabl auth host, or localhost for development.",
        "tokenUrl");
}
