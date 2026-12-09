using System.Text.Json;

namespace Verifiabl.Transport;

/// <summary>An OAuth client-credentials token response.</summary>
internal sealed class TokenResponse
{
    private TokenResponse(string accessToken, double expiresInSeconds)
    {
        AccessToken = accessToken;
        ExpiresInSeconds = expiresInSeconds;
    }

    internal string AccessToken { get; }

    internal double ExpiresInSeconds { get; }

    /// <summary>Parse a token response, or return null when its shape is unexpected.</summary>
    internal static TokenResponse? FromWire(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        string? accessToken = ReadString(root, "access_token");
        string? tokenType = ReadString(root, "token_type");
        if (accessToken is null
            || !IsHeaderSafe(accessToken)
            // RFC 6749 §7.1: token_type is case-insensitive.
            || !string.Equals(tokenType, "Bearer", StringComparison.OrdinalIgnoreCase)
            || !root.TryGetProperty("expires_in", out JsonElement expiresElement)
            || expiresElement.ValueKind != JsonValueKind.Number)
        {
            return null;
        }

        double expiresIn = expiresElement.GetDouble();
        if (double.IsNaN(expiresIn) || double.IsInfinity(expiresIn) || expiresIn <= 0)
        {
            return null;
        }

        return new TokenResponse(accessToken, expiresIn);
    }

    /// <summary>
    /// Whether the token is non-empty visible ASCII. Anything else would make
    /// the Authorization header invalid, and a header error could quote the token.
    /// </summary>
    private static bool IsHeaderSafe(string token)
    {
        if (token.Length == 0)
        {
            return false;
        }

        foreach (char character in token)
        {
            if (character < '!' || character > '~')
            {
                return false;
            }
        }

        return true;
    }

    private static string? ReadString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
