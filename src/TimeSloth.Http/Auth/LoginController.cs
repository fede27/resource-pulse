using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using TimeSloth.Common.Results;
using TimeSloth.Services.Identity.Login;

namespace TimeSloth.Http.Auth;

/// <summary>
/// The server side of our own login page (ADR-0031).
/// </summary>
/// <remarks>
/// <para>
/// <b>The only anonymous surface in the application</b>, and it exists for one
/// reason: driving Zitadel's Session API requires a credential with the
/// <c>IAM_LOGIN_CLIENT</c> role, which can finalise an authorization request for
/// any user. That credential cannot live in a browser, so these endpoints
/// stand between the page and Zitadel.
/// </para>
/// <para>
/// Being anonymous, it is exempt from the <c>Viewer</c> fallback policy, from
/// tenant resolution and from access resolution — necessarily so: the caller has
/// no token yet, therefore no organization, therefore no tenant. It is also the
/// deliberate exception recorded in <c>EndpointAuthorizationTests</c>: every other
/// write endpoint in this assembly must name a role.
/// </para>
/// <para>
/// Nothing here decides who may do what. Authorization still happens exactly where
/// it did before — the membership store, after the token comes back (ADR-0030).
/// </para>
/// </remarks>
[Route("api/auth")]
[ApiController]
[AllowAnonymous]
[EnableRateLimiting(LoginRateLimiting.PolicyName)]
public sealed class LoginController(
    IZitadelLoginService service,
    IInvitationAccessService invitations,
    PasswordResetQueue passwordResets,
    LoginPageSettings page,
    PendingLoginSessionCookie sessionCookie,
    PendingGoogleSignInCookie googleCookie) : ControllerFoundation
{
    /// <summary>
    /// Confirms the authorization request the page was handed, and returns the
    /// login hint to prefill with.
    /// </summary>
    [HttpGet("auth-request/{authRequestId}")]
    [ProducesResponseType<AuthRequestInfoDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetAuthRequestAsync(string authRequestId, CancellationToken ct) =>
        FromResult(await service.GetAuthRequestAsync(authRequestId, ct));

    /// <summary>Verifies credentials and, when nothing more is required, completes the sign-in.</summary>
    [HttpPost("login")]
    [ProducesResponseType<LoginResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ValidationProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> LoginAsync([FromBody] LoginRequestDto dto, CancellationToken ct)
    {
        var result = await service.SignInAsync(dto.AuthRequestId, dto.LoginName, dto.Password, ct);
        return Respond(result);
    }

    /// <summary>Replaces a password Zitadel demanded be changed, then completes the sign-in.</summary>
    /// <remarks>
    /// The session proving the previous password was correct comes from the
    /// http-only cookie, never from the request body — otherwise anybody could set
    /// anybody's password by naming their user id.
    /// </remarks>
    [HttpPost("password-change")]
    [ProducesResponseType<LoginResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ValidationProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> ChangePasswordAsync(
        [FromBody] ChangePasswordRequestDto dto,
        CancellationToken ct)
    {
        var pending = sessionCookie.Read(Request);

        if (pending is null) return SignInExpired();

        var result = await service.ChangePasswordAsync(dto.AuthRequestId, pending, dto.NewPassword, ct);
        return Respond(result);
    }

    /// <summary>Asks for a password-reset mail.</summary>
    /// <remarks>
    /// Always 202, whether the account exists, does not, or has no password. The
    /// request is only queued here — nothing has been looked up when the answer
    /// leaves, so there is nothing in its content or its timing to read.
    /// </remarks>
    [HttpPost("password-forgot")]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    [ProducesResponseType<ValidationProblemDetails>(StatusCodes.Status400BadRequest)]
    public IActionResult ForgotPassword([FromBody] ForgotPasswordRequestDto dto)
    {
        // A full queue is dropped in silence for the same reason.
        passwordResets.TryEnqueue(dto.LoginName.Trim());
        return Accepted();
    }

    /// <summary>Sets a new password with the code from the reset mail. Signs nobody in.</summary>
    [HttpPost("password-reset")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ValidationProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> ResetPasswordAsync(
        [FromBody] ResetPasswordRequestDto dto,
        CancellationToken ct) =>
        FromResult(await service.ResetPasswordAsync(dto.UserId, dto.Code, dto.NewPassword, ct));

    /// <summary>The password rules to show next to a new-password field.</summary>
    [HttpGet("password-policy")]
    [ProducesResponseType<PasswordPolicyDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetPasswordPolicyAsync(CancellationToken ct) =>
        FromResult(await service.GetPasswordPolicyAsync(ct));

    /// <summary>Which ways in the page should offer. Configuration only: asks nobody.</summary>
    [HttpGet("sign-in-options")]
    [ProducesResponseType<SignInOptionsDto>(StatusCodes.Status200OK)]
    public IActionResult GetSignInOptions() => Ok(new SignInOptionsDto { Google = page.IsGoogleEnabled });

    /// <summary>Opens a Google sign-in and returns the address to send the browser to.</summary>
    [HttpPost("google/start")]
    [ProducesResponseType<GoogleSignInStartDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ValidationProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> StartGoogleAsync(
        [FromBody] StartGoogleSignInRequestDto dto,
        CancellationToken ct)
    {
        string? invited = null;
        if (!string.IsNullOrEmpty(dto.InvitationToken))
        {
            var address = await invitations.GetInvitedAddressAsync(dto.InvitationToken, ct);
            if (address.IsFailure) return FromResult(address);
            invited = address.Value;
        }

        var result = await service.StartGoogleSignInAsync(dto.AuthRequestId, ct);
        if (result.IsSuccess)
            googleCookie.Write(Response, new PendingGoogleSignIn { AuthRequestId = dto.AuthRequestId, InvitedAddress = invited });

        return FromResult(result);
    }

    /// <summary>Completes a Google sign-in with what came back on the return address.</summary>
    /// <remarks>
    /// Only for the browser that started it, and only for the authorization request it
    /// started from: the cookie is what makes somebody else's finished intent, pasted
    /// into a link, worthless.
    /// </remarks>
    [HttpPost("google/complete")]
    [ProducesResponseType<LoginResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ValidationProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> CompleteGoogleAsync(
        [FromBody] CompleteGoogleSignInRequestDto dto,
        CancellationToken ct)
    {
        if (googleCookie.Read(Request) is not { } pending || pending.AuthRequestId != dto.AuthRequestId)
            return SignInExpired();

        var result = await service.CompleteGoogleSignInAsync(
            dto.AuthRequestId, dto.IntentId, dto.IntentToken, pending.InvitedAddress, ct);

        if (result.IsSuccess && result.Value.GoogleLink is { } link)
        {
            googleCookie.Write(Response, new PendingGoogleSignIn { AuthRequestId = dto.AuthRequestId, Link = link });
            return Ok(result.Value.Result);
        }

        return Respond(result);
    }

    /// <summary>Links Google to the existing account whose password is proved here, then completes the sign-in.</summary>
    /// <remarks>
    /// Which account, and which Google identity, come from the cookie the previous step
    /// wrote — never from the body, or the caller would choose whose account to open.
    /// </remarks>
    [HttpPost("google/link")]
    [ProducesResponseType<LoginResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ValidationProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> LinkGoogleAsync(
        [FromBody] LinkGoogleRequestDto dto,
        CancellationToken ct)
    {
        if (googleCookie.Read(Request) is not { Link: { } link } pending || pending.AuthRequestId != dto.AuthRequestId)
            return SignInExpired();

        return Respond(await service.LinkGoogleAsync(dto.AuthRequestId, link, dto.Password, ct));
    }

    /// <summary>Reads the invitation behind a link, for the welcome page.</summary>
    /// <remarks>A POST so that the token travels in the body and in no log.</remarks>
    [HttpPost("invitation")]
    [ProducesResponseType<InvitationDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ValidationProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> OpenInvitationAsync([FromBody] OpenInvitationRequestDto dto, CancellationToken ct) =>
        FromResult(await invitations.OpenAsync(dto.Token, ct));

    /// <summary>Creates the account of the invited address and completes the sign-in.</summary>
    [HttpPost("invitation/accept")]
    [ProducesResponseType<LoginResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ValidationProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> AcceptInvitationAsync([FromBody] AcceptInvitationRequestDto dto, CancellationToken ct) =>
        Respond(await invitations.AcceptAsync(dto, ct));

    private IActionResult SignInExpired() => FromResult(ServiceResult<LoginResultDto>.Failure(ServiceError.Conflict(
        ProblemCode.SignInExpired,
        "The sign-in has expired. Start again from the application.",
        new Dictionary<string, object?>())));

    /// <summary>
    /// Splits the outcome: the public half goes on the wire, the session half goes
    /// into the cookie. This is the one place that knows the difference.
    /// </summary>
    private IActionResult Respond(ServiceResult<LoginOutcome> result)
    {
        if (result.IsFailure) return FromResult(result);

        var outcome = result.Value;

        if (outcome.Session is not null) sessionCookie.Write(Response, outcome.Session);
        // Nothing further to authorise once the callback URL is out: the cookie
        // would only be a credential left lying around.
        else sessionCookie.Clear(Response);
        googleCookie.Clear(Response);

        return Ok(outcome.Result);
    }
}
