using TimeSloth.Common.Results;

namespace TimeSloth.Services.Identity.Login;

/// <param name="Email">Verified: somebody read a mail of ours sent to it.</param>
public sealed record NewAccount(string Email, string GivenName, string FamilyName, string Password);

/// <summary>
/// Drives Zitadel's Session API on behalf of our own login page (ADR-0031).
/// </summary>
/// <remarks>
/// <para>
/// This is the server side of "bring your own login UI": the browser never talks
/// to Zitadel's session endpoints, because doing so requires a credential with the
/// <c>IAM_LOGIN_CLIENT</c> role that can finalise an authorization request for
/// <b>any</b> user.
/// </para>
/// <para>
/// It sits <b>beside</b> the OIDC flow, not inside it. Everything downstream of
/// the callback URL — code exchange, PKCE, token validation, tenant resolution,
/// membership — is untouched (ADR-0029/0030).
/// </para>
/// </remarks>
public interface IZitadelLoginService
{
    /// <summary>Confirms an authorization request exists and reads its login hint.</summary>
    Task<ServiceResult<AuthRequestInfoDto>> GetAuthRequestAsync(string authRequestId, CancellationToken ct = default);

    /// <summary>Verifies the credentials and, when nothing else is required, finalises the authorization request.</summary>
    Task<ServiceResult<LoginOutcome>> SignInAsync(
        string authRequestId,
        string loginName,
        string password,
        CancellationToken ct = default);

    /// <summary>
    /// Replaces the password of an already password-verified session, then
    /// finalises the authorization request.
    /// </summary>
    Task<ServiceResult<LoginOutcome>> ChangePasswordAsync(
        string authRequestId,
        PendingLoginSession session,
        string newPassword,
        CancellationToken ct = default);

    /// <summary>
    /// Mails a reset link to the account behind this login name, when there is one
    /// that has a password.
    /// </summary>
    /// <remarks>
    /// Returns nothing on purpose: whether a mail left is exactly what an anonymous
    /// caller must not learn. Called from the background, never awaited by a request.
    /// </remarks>
    Task SendPasswordResetAsync(string loginName, CancellationToken ct = default);

    /// <summary>Sets a new password against the code from the reset mail. Signs nobody in.</summary>
    Task<ServiceResult<Unit>> ResetPasswordAsync(
        string userId,
        string code,
        string newPassword,
        CancellationToken ct = default);

    /// <summary>
    /// Whether this address already signs in here. Only for a caller who has proved the
    /// mailbox is theirs: to anybody else it is an account-enumeration oracle.
    /// </summary>
    Task<bool> HasAccountAsync(string email, CancellationToken ct = default);

    /// <summary>
    /// Creates an account whose address the caller has already verified, then signs it
    /// in. Refused when the address has one.
    /// </summary>
    Task<ServiceResult<LoginOutcome>> SignUpAsync(string authRequestId, NewAccount account, CancellationToken ct = default);

    /// <summary>Opens a Google sign-in for this authorization request.</summary>
    Task<ServiceResult<GoogleSignInStartDto>> StartGoogleSignInAsync(
        string authRequestId,
        CancellationToken ct = default);

    /// <summary>
    /// Turns the intent Google's answer produced into a sign-in: of the linked user,
    /// of a new one where the provider's options allow it, or — when the address
    /// already has an unlinked account — into a request for its password.
    /// </summary>
    /// <param name="onlyFor">
    /// The one address accepted, when the sign-in started from an invitation. Compared
    /// before anything is created: the wrong Google account must leave nothing behind.
    /// </param>
    Task<ServiceResult<LoginOutcome>> CompleteGoogleSignInAsync(
        string authRequestId,
        string intentId,
        string intentToken,
        string? onlyFor = null,
        CancellationToken ct = default);

    /// <summary>
    /// Links Google to an existing account once its password is proved, then
    /// finalises the authorization request.
    /// </summary>
    Task<ServiceResult<LoginOutcome>> LinkGoogleAsync(
        string authRequestId,
        GoogleLinkCandidate candidate,
        string password,
        CancellationToken ct = default);

    /// <summary>The instance's password complexity rules, for the page to display.</summary>
    Task<ServiceResult<PasswordPolicyDto>> GetPasswordPolicyAsync(CancellationToken ct = default);
}
