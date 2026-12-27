using Microsoft.AspNetCore.DataProtection;
using TimeSloth.Services.Identity.Login;

namespace TimeSloth.Http.Auth;

/// <summary>
/// Carries a password-verified Zitadel session between the two steps of the
/// mandatory-password-change flow (ADR-0031).
/// </summary>
/// <remarks>
/// The session token is a bearer credential for an authenticated session, so it
/// must not be handed to the page and posted back.
/// </remarks>
public sealed class PendingLoginSessionCookie(IDataProtectionProvider provider)
    : ProtectedLoginCookie<PendingLoginSession>(provider, CookieName, "TimeSloth.PendingLoginSession.v1")
{
    public const string CookieName = "rp_login_session";
}

/// <summary>
/// Ties a Google sign-in to the browser that started it, and carries the verified
/// identity to the linking step (see <see cref="PendingGoogleSignIn"/>).
/// </summary>
public sealed class PendingGoogleSignInCookie(IDataProtectionProvider provider)
    : ProtectedLoginCookie<PendingGoogleSignIn>(provider, CookieName, "TimeSloth.PendingGoogleSignIn.v1")
{
    public const string CookieName = "rp_login_google";
}
