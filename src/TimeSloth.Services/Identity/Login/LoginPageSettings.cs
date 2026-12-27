namespace TimeSloth.Services.Identity.Login;

/// <summary>
/// Where our own login page lives, for the links that leave the application and
/// have to come back to it: the password-reset mail and the identity provider's
/// return address.
/// </summary>
/// <remarks>
/// Configuration, never the request's <c>Host</c> header. A reset link built from
/// a header the caller chooses would mail somebody else's reset code to a host of
/// the caller's choosing.
/// </remarks>
public sealed record LoginPageSettings
{
    public const string AppOriginKey = "Login:AppOrigin";
    public const string GoogleIdpIdKey = "Zitadel:GoogleIdpId";

    /// <summary>Scheme and host of the SPA, no trailing slash. Null when not configured (the FakeAuth dev loop).</summary>
    public string? AppOrigin { get; init; }

    /// <summary>
    /// Zitadel's id of the Google provider. Not a secret, but the browser has no use
    /// for it: it asks for "Google" and the server knows which provider that is.
    /// Null means the page offers no Google button.
    /// </summary>
    public string? GoogleIdpId { get; init; }

    public bool IsGoogleEnabled => AppOrigin is not null && GoogleIdpId is not null;

    /// <summary>
    /// Normalises a configured origin. Anything but a bare http(s) origin is a
    /// configuration error, reported at startup rather than in a broken mail.
    /// </summary>
    public static LoginPageSettings From(string? configured, string? googleIdpId = null)
    {
        var google = string.IsNullOrWhiteSpace(googleIdpId) ? null : googleIdpId.Trim();
        if (string.IsNullOrWhiteSpace(configured)) return new LoginPageSettings { GoogleIdpId = google };

        if (!Uri.TryCreate(configured, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            || uri.AbsolutePath != "/" || uri.Query.Length > 0 || uri.Fragment.Length > 0)
            throw new InvalidOperationException(
                $"{AppOriginKey} must be an origin like https://host (no path): '{configured}'.");

        return new LoginPageSettings { AppOrigin = uri.GetLeftPart(UriPartial.Authority), GoogleIdpId = google };
    }
}
