using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using TimeSloth.Common.Results;

namespace TimeSloth.Services.Identity.Login;

/// <inheritdoc cref="IZitadelLoginService"/>
public sealed class ZitadelLoginService(
    HttpClient http,
    LoginPageSettings page,
    PasswordResetQueue resets,
    ILogger<ZitadelLoginService> logger) : IZitadelLoginService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// The one answer every credential failure collapses into.
    /// </summary>
    /// <remarks>
    /// Zitadel distinguishes "no such user" from "wrong password", and the
    /// distinction is exactly what turns an anonymous endpoint into an account
    /// enumeration oracle. The page shows a single sentence for both; the real
    /// reason is logged server-side.
    /// </remarks>
    private static readonly ServiceError InvalidCredentials =
        Refusal(ProblemCode.InvalidCredentials, "Invalid credentials.");

    private static ServiceError Refusal(ProblemCode code, string message) =>
        ServiceError.Conflict(code, message, new Dictionary<string, object?>());

    /// <summary>Zitadel error ids that mean "this account is locked out", not "wrong password".</summary>
    /// <remarks>
    /// Deliberately <b>not</b> collapsed into <see cref="InvalidCredentials"/>.
    /// It does confirm the account exists, but the alternative is worse: somebody
    /// who is locked out reads "wrong password", keeps trying, and stays locked.
    /// Every mainstream identity provider makes the same trade.
    /// </remarks>
    private static readonly string[] LockoutErrorIds = ["COMMAND-JLK35", "COMMAND-SFA3t"];

    /// <summary>
    /// The longest password Zitadel can hash (bcrypt), in UTF-8 bytes. Its policy
    /// does not mention it, and exceeding it comes back as a 500 with no reason,
    /// several seconds later — so it is the one rule checked here, before asking.
    /// </summary>
    private const int MaxPasswordBytes = 72;

    private static bool IsTooLong(string password) => Encoding.UTF8.GetByteCount(password) > MaxPasswordBytes;

    public async Task<ServiceResult<AuthRequestInfoDto>> GetAuthRequestAsync(
        string authRequestId,
        CancellationToken ct = default)
    {
        var (ok, payload) = await SendAsync(
            HttpMethod.Get, $"/v2/oidc/auth_requests/{Uri.EscapeDataString(authRequestId)}", null, ct);

        if (!ok)
            return ServiceResult<AuthRequestInfoDto>.NotFound(
                "The authorization request is unknown or has expired.");

        return ServiceResult<AuthRequestInfoDto>.Success(new AuthRequestInfoDto
        {
            AuthRequestId = authRequestId,
            LoginHint = payload?["authRequest"]?["loginHint"]?.GetValue<string>()
        });
    }

    public async Task<ServiceResult<LoginOutcome>> SignInAsync(
        string authRequestId,
        string loginName,
        string password,
        CancellationToken ct = default)
    {
        var authRequest = await GetAuthRequestAsync(authRequestId, ct);
        if (authRequest.IsFailure) return ServiceResult<LoginOutcome>.Failure(authRequest.Error!);

        // The user check and the password check go in ONE call on purpose: Zitadel
        // resolves the login name and verifies the password atomically, so this
        // service never has a branch that distinguishes "unknown user" from "wrong
        // password" — the enumeration oracle cannot be reintroduced by accident.
        var (created, session) = await SendAsync(HttpMethod.Post, "/v2/sessions", new
        {
            checks = new
            {
                user = new { loginName },
                password = new { password }
            }
        }, ct);

        if (!created) return CredentialFailure(loginName, session);

        var pending = await ReadSessionAsync(session, ct);
        if (pending is null) return ServiceResult<LoginOutcome>.Failure(IdentityProviderUnavailable);

        if (await HasSecondFactorAsync(pending.UserId, ct)) return AdditionalFactorRequired;

        return await FinalisePasswordSignInAsync(authRequestId, pending, ct);
    }

    /// <summary>
    /// Fail SAFE, not fail open. Zitadel does not re-check the login policy when an
    /// authorization request is finalised — the login UI is trusted to have done it.
    /// So a user carrying a second factor must NOT be completed on a password, or on
    /// Google's word, alone: that would silently downgrade their authentication.
    /// </summary>
    private static ServiceResult<LoginOutcome> AdditionalFactorRequired =>
        ServiceResult<LoginOutcome>.Success(new LoginOutcome
        {
            Result = new LoginResultDto { Step = LoginStep.AdditionalFactorRequired }
        });

    private async Task<ServiceResult<LoginOutcome>> FinalisePasswordSignInAsync(
        string authRequestId,
        PendingLoginSession session,
        CancellationToken ct)
    {
        if (await IsPasswordChangeRequiredAsync(session.UserId, ct))
            return ServiceResult<LoginOutcome>.Success(new LoginOutcome
            {
                Result = new LoginResultDto { Step = LoginStep.PasswordChangeRequired },
                Session = session
            });

        return await FinaliseAsync(authRequestId, session, ct);
    }

    /// <summary>The session just created, with the user Zitadel verified it for. Null when it names none.</summary>
    private async Task<PendingLoginSession?> ReadSessionAsync(JsonNode? created, CancellationToken ct)
    {
        if (created?["sessionId"]?.GetValue<string>() is not { } id
            || created["sessionToken"]?.GetValue<string>() is not { } token
            || await ReadVerifiedUserIdAsync(id, ct) is not { } userId)
        {
            logger.LogError("Zitadel created a session that carries no verified user.");
            return null;
        }

        return new PendingLoginSession { SessionId = id, SessionToken = token, UserId = userId };
    }

    public async Task<ServiceResult<LoginOutcome>> ChangePasswordAsync(
        string authRequestId,
        PendingLoginSession session,
        string newPassword,
        CancellationToken ct = default)
    {
        // No `verification` block: the login client holds `user.credential.write`,
        // and the right to set this password was established by the password check
        // that produced the session carried in the (encrypted, http-only) cookie.
        // Re-collecting the current password would mean either asking for it twice
        // or stashing it somewhere — both worse than relying on the verified
        // session we already hold.
        if (IsTooLong(newPassword)) return ServiceResult<LoginOutcome>.Failure(PasswordRejected("tooLong"));

        var reply = await SendAsync(
            HttpMethod.Post,
            $"/v2/users/{Uri.EscapeDataString(session.UserId)}/password",
            new { newPassword = new { password = newPassword, changeRequired = false } },
            ct);

        if (!reply.Ok)
        {
            logger.LogWarning("Zitadel refused the password change for user {UserId}: {Payload}",
                session.UserId, reply.Payload?.ToJsonString());

            // A broken call is not the user's password at all; a refusal no rule
            // accounts for is a password we cannot explain.
            return ServiceResult<LoginOutcome>.Failure(reply.IsRefusal
                ? PasswordRejected(await FindBrokenRuleAsync(newPassword, ct) ?? "other")
                : IdentityProviderUnavailable);
        }

        return await FinaliseAsync(authRequestId, session, ct);
    }

    public async Task SendPasswordResetAsync(string loginName, CancellationToken ct = default)
    {
        if (page.AppOrigin is null)
        {
            logger.LogError("{Key} is not configured: no password-reset link can be built.",
                LoginPageSettings.AppOriginKey);
            return;
        }

        var (found, payload) = await SendAsync(HttpMethod.Post, "/v2/users", new
        {
            query = new { limit = 2 },
            queries = new object[]
            {
                new { loginNameQuery = new { loginName, method = "TEXT_QUERY_METHOD_EQUALS_IGNORE_CASE" } }
            }
        }, ct);

        if (!found)
        {
            logger.LogWarning("Password reset: the user search failed: {Payload}", payload?.ToJsonString());
            return;
        }

        // Two matches would mean choosing whose password to reset. Nobody's, then.
        if (payload?["result"] is not JsonArray { Count: 1 } users
            || users[0]?["userId"]?.GetValue<string>() is not { } userId)
        {
            logger.LogInformation("Password reset asked for {LoginName}: {Count} matching accounts, no mail sent.",
                loginName, (payload?["result"] as JsonArray)?.Count ?? 0);
            return;
        }

        // Zitadel WOULD mail a user who has no password, and following that link
        // gives a federated account a second way in that nobody asked for.
        var methods = await ReadAuthMethodsAsync(userId, ct);
        if (methods?.Contains(PasswordMethod) != true)
        {
            logger.LogInformation("Password reset asked for user {UserId}, who has no password: no mail sent.", userId);
            return;
        }

        if (!resets.TryClaimMail(userId))
        {
            logger.LogInformation("Password reset asked again for user {UserId} within the cooldown.", userId);
            return;
        }

        var (sent, refusal) = await SendAsync(
            HttpMethod.Post,
            $"/v2/users/{Uri.EscapeDataString(userId)}/password_reset",
            new
            {
                sendLink = new
                {
                    notificationType = "NOTIFICATION_TYPE_Email",
                    // Zitadel fills the placeholders in.
                    urlTemplate = page.AppOrigin + "/login/reset?userId={{.UserID}}&code={{.Code}}"
                }
            }, ct);

        if (sent) logger.LogInformation("Password-reset mail requested for user {UserId}.", userId);
        else logger.LogWarning("Zitadel refused the password reset for user {UserId}: {Payload}",
            userId, refusal?.ToJsonString());
    }

    public async Task<ServiceResult<Unit>> ResetPasswordAsync(
        string userId,
        string code,
        string newPassword,
        CancellationToken ct = default)
    {
        // Says nothing about the account: it depends only on what was typed.
        if (IsTooLong(newPassword)) return ServiceResult<Unit>.Failure(PasswordRejected("tooLong"));

        // A password refused by the policy does not spend the code: the same link
        // works for the next attempt.
        var reply = await SendAsync(
            HttpMethod.Post,
            $"/v2/users/{Uri.EscapeDataString(userId)}/password",
            new
            {
                newPassword = new { password = newPassword, changeRequired = false },
                verificationCode = code
            }, ct);

        if (reply.Ok) return ServiceResult<Unit>.Success(Unit.Value);

        logger.LogInformation("Password reset refused for user {UserId}: {Payload}",
            userId, reply.Payload?.ToJsonString());

        if (!reply.IsRefusal) return ServiceResult<Unit>.Failure(IdentityProviderUnavailable);

        // The password first: a weak one is wrong whatever the link is worth. It
        // depends only on what was typed, so it says nothing about the account.
        if (await FindBrokenRuleAsync(newPassword, ct) is { } rule)
            return ServiceResult<Unit>.Failure(PasswordRejected(rule));

        // Zitadel tells an unknown user, a wrong code and a spent one apart. The
        // page is anonymous, so here they are one answer.
        return ServiceResult<Unit>.Failure(Refusal(
            ProblemCode.PasswordResetLinkInvalid,
            "The reset link is expired, already used or not valid."));
    }

    public async Task<ServiceResult<PasswordPolicyDto>> GetPasswordPolicyAsync(CancellationToken ct = default)
    {
        var (ok, payload) = await SendAsync(HttpMethod.Get, "/v2/settings/password/complexity", null, ct);

        if (!ok || payload?["settings"] is not { } settings)
            return ServiceResult<PasswordPolicyDto>.Failure(IdentityProviderUnavailable);

        // protobuf JSON: 64-bit integers travel as strings, and false is omitted.
        bool Requires(string rule) => settings[rule]?.GetValue<bool>() == true;

        return ServiceResult<PasswordPolicyDto>.Success(new PasswordPolicyDto
        {
            MinLength = int.TryParse(settings["minLength"]?.ToString(), out var min) ? min : 0,
            RequiresUppercase = Requires("requiresUppercase"),
            RequiresLowercase = Requires("requiresLowercase"),
            RequiresNumber = Requires("requiresNumber"),
            RequiresSymbol = Requires("requiresSymbol")
        });
    }

    public async Task<ServiceResult<GoogleSignInStartDto>> StartGoogleSignInAsync(
        string authRequestId,
        CancellationToken ct = default)
    {
        if (!page.IsGoogleEnabled) return ServiceResult<GoogleSignInStartDto>.Failure(GoogleUnavailable);

        // Checked before leaving: finding out after the round trip to Google that the
        // request was dead all along costs the user the whole trip.
        if ((await GetAuthRequestAsync(authRequestId, ct)).IsFailure)
            return ServiceResult<GoogleSignInStartDto>.Failure(SignInExpired);

        // Zitadel leaves enforcing the login policy to the login UI, which is us.
        var (read, policy) = await SendAsync(HttpMethod.Get, "/v2/settings/login", null, ct);
        if (!read) return ServiceResult<GoogleSignInStartDto>.Failure(IdentityProviderUnavailable);
        if (policy?["settings"]?["allowExternalIdp"]?.GetValue<bool>() != true)
        {
            logger.LogWarning("Google sign-in refused: the login policy does not allow external providers.");
            return ServiceResult<GoogleSignInStartDto>.Failure(GoogleUnavailable);
        }

        // One address for both outcomes: Zitadel appends id and token to it on
        // success, error on failure, and keeps the query it already has.
        var returnUrl = $"{page.AppOrigin}/login?authRequest={Uri.EscapeDataString(authRequestId)}&provider=google";

        var (ok, payload) = await SendAsync(HttpMethod.Post, "/v2/idp_intents", new
        {
            idpId = page.GoogleIdpId,
            urls = new { successUrl = returnUrl, failureUrl = returnUrl }
        }, ct);

        if (!ok || payload?["authUrl"]?.GetValue<string>() is not { Length: > 0 } authUrl)
        {
            logger.LogError("Zitadel did not start a Google sign-in for provider {IdpId}: {Payload}",
                page.GoogleIdpId, payload?.ToJsonString());
            return ServiceResult<GoogleSignInStartDto>.Failure(GoogleUnavailable);
        }

        return ServiceResult<GoogleSignInStartDto>.Success(new GoogleSignInStartDto { AuthUrl = authUrl });
    }

    public async Task<ServiceResult<LoginOutcome>> CompleteGoogleSignInAsync(
        string authRequestId,
        string intentId,
        string intentToken,
        string? onlyFor = null,
        CancellationToken ct = default)
    {
        var intent = await ReadGoogleIntentAsync(intentId, intentToken, ct);
        if (intent is null) return ServiceResult<LoginOutcome>.Failure(SignInExpired);

        if (onlyFor is not null && !string.Equals(intent.Email, onlyFor, StringComparison.OrdinalIgnoreCase))
            return ServiceResult<LoginOutcome>.Failure(intent.Email is null
                ? GoogleEmailNotVerified
                : ServiceError.Conflict(
                    ProblemCode.InvitationAddressMismatch,
                    "The Google account is not the invited address.",
                    new Dictionary<string, object?> { ["invited"] = onlyFor, ["used"] = intent.Email }));

        var userId = intent.LinkedUserId;
        if (userId is null)
        {
            var resolved = await ResolveUnlinkedAsync(intent, ct);
            if (resolved.IsFailure) return ServiceResult<LoginOutcome>.Failure(resolved.Error!);

            if (resolved.Value.LinkTo is { } existing)
                return ServiceResult<LoginOutcome>.Success(new LoginOutcome
                {
                    Result = new LoginResultDto { Step = LoginStep.GoogleLinkRequired, Email = intent.Email },
                    GoogleLink = new GoogleLinkCandidate
                    {
                        IntentId = intentId, IntentToken = intentToken, UserId = existing
                    }
                });

            userId = resolved.Value.Created!;
        }

        var (created, session) = await OpenSessionAsync(new
        {
            user = new { userId },
            idpIntent = new { idpIntentId = intentId, idpIntentToken = intentToken }
        }, isNewUser: intent.LinkedUserId is null, ct);

        if (!created)
        {
            // An intent is good for one session: a reload of the return page ends here.
            logger.LogWarning("Zitadel refused the Google session for user {UserId}: {Payload}",
                userId, session?.ToJsonString());
            return ServiceResult<LoginOutcome>.Failure(SignInExpired);
        }

        var pending = await ReadSessionAsync(session, ct);
        if (pending is null) return ServiceResult<LoginOutcome>.Failure(IdentityProviderUnavailable);

        if (await HasSecondFactorAsync(pending.UserId, ct)) return AdditionalFactorRequired;

        return await FinaliseAsync(authRequestId, pending, ct);
    }

    /// <summary>
    /// Opens a session with these checks. Zitadel builds its read side asynchronously:
    /// for a moment, the user it has just created "could not be found". Only a new user
    /// is waited for.
    /// </summary>
    private async Task<Reply> OpenSessionAsync(object checks, bool isNewUser, CancellationToken ct)
    {
        var opened = await SendAsync(HttpMethod.Post, "/v2/sessions", new { checks }, ct);
        for (var retry = 0; !opened.Ok && isNewUser && retry < NewUserRetries; retry++)
        {
            await Task.Delay(NewUserRetryDelay, ct);
            opened = await SendAsync(HttpMethod.Post, "/v2/sessions", new { checks }, ct);
        }

        return opened;
    }

    public async Task<bool> HasAccountAsync(string email, CancellationToken ct = default)
    {
        // Unreadable counts as "no": the page then offers a password, and creating the
        // account is refused if there is one after all.
        var (ok, found) = await SearchByAddressAsync(email, ct);
        return ok && found?["result"] is JsonArray { Count: > 0 };
    }

    public async Task<ServiceResult<LoginOutcome>> SignUpAsync(
        string authRequestId, NewAccount account, CancellationToken ct = default)
    {
        // First, or an account would be created for a sign-in that cannot be completed.
        if ((await GetAuthRequestAsync(authRequestId, ct)).IsFailure)
            return ServiceResult<LoginOutcome>.Failure(SignInExpired);

        if (IsTooLong(account.Password)) return ServiceResult<LoginOutcome>.Failure(PasswordRejected("tooLong"));

        var (searched, found) = await SearchByAddressAsync(account.Email, ct);
        if (!searched) return ServiceResult<LoginOutcome>.Failure(IdentityProviderUnavailable);
        if (found?["result"] is JsonArray { Count: > 0 })
            return ServiceResult<LoginOutcome>.Failure(ServiceError.Conflict(
                ProblemCode.InvitationAccountExists,
                "An account with this address already exists.",
                new Dictionary<string, object?> { ["email"] = account.Email }));

        var made = await SendAsync(HttpMethod.Post, "/v2/users/human", new
        {
            username = account.Email,
            profile = new { givenName = account.GivenName, familyName = account.FamilyName },
            // Verified by the link, which was only ever in that mailbox. It is what lets
            // the invite be claimed by address.
            email = new { email = account.Email, isVerified = true },
            password = new { password = account.Password, changeRequired = false }
        }, ct);

        if (!made.Ok || made.Payload?["userId"]?.GetValue<string>() is not { } userId)
        {
            logger.LogWarning("Zitadel refused to create a user from an invitation: {Payload}", made.Payload?.ToJsonString());
            return ServiceResult<LoginOutcome>.Failure(made.IsRefusal
                ? PasswordRejected(await FindBrokenRuleAsync(account.Password, ct) ?? "other")
                : IdentityProviderUnavailable);
        }

        logger.LogInformation("User {UserId} created from an invitation.", userId);

        var (opened, session) = await OpenSessionAsync(new
        {
            user = new { userId },
            password = new { password = account.Password }
        }, isNewUser: true, ct);

        // The account exists by now, so from here on the way in is the ordinary one.
        if (!opened || await ReadSessionAsync(session, ct) is not { } pending)
            return ServiceResult<LoginOutcome>.Failure(SignInExpired);

        // No second factor to look for: this user has existed for a second, with a password.
        return await FinaliseAsync(authRequestId, pending, ct);
    }

    public async Task<ServiceResult<LoginOutcome>> LinkGoogleAsync(
        string authRequestId,
        GoogleLinkCandidate candidate,
        string password,
        CancellationToken ct = default)
    {
        var (created, session) = await SendAsync(HttpMethod.Post, "/v2/sessions", new
        {
            checks = new
            {
                user = new { userId = candidate.UserId },
                password = new { password }
            }
        }, ct);

        if (!created) return CredentialFailure(candidate.UserId, session);

        var pending = await ReadSessionAsync(session, ct);
        if (pending is null) return ServiceResult<LoginOutcome>.Failure(IdentityProviderUnavailable);

        // Before the link, not after: a password alone does not prove an account that
        // has a second factor, so it must not be enough to add a new way into it.
        if (await HasSecondFactorAsync(pending.UserId, ct)) return AdditionalFactorRequired;

        // Read again rather than remembered: Zitadel is who says the intent still holds.
        var intent = await ReadGoogleIntentAsync(candidate.IntentId, candidate.IntentToken, ct);
        if (intent is null) return ServiceResult<LoginOutcome>.Failure(SignInExpired);

        var (linked, refusal) = await SendAsync(
            HttpMethod.Post,
            $"/v2/users/{Uri.EscapeDataString(pending.UserId)}/links",
            new { idpLink = intent.Link },
            ct);

        if (!linked)
        {
            logger.LogWarning("Zitadel refused to link Google to user {UserId}: {Payload}",
                pending.UserId, refusal?.ToJsonString());
            return ServiceResult<LoginOutcome>.Failure(IdentityProviderUnavailable);
        }

        logger.LogInformation("Google linked to user {UserId}, who proved the account's password.", pending.UserId);
        return await FinalisePasswordSignInAsync(authRequestId, pending, ct);
    }

    /// <summary>
    /// What to do with a Google identity no account is linked to: name the account to
    /// link, or create one.
    /// </summary>
    /// <remarks>
    /// With our own login page both decisions are ours, so the provider's options are
    /// honoured here. <c>autoLinking</c> is the exception, on purpose: linking by
    /// address alone would hand an account to whoever holds the mailbox, so it always
    /// takes the password whatever that option says.
    /// </remarks>
    private async Task<ServiceResult<(string? LinkTo, string? Created)>> ResolveUnlinkedAsync(
        GoogleIntent intent,
        CancellationToken ct)
    {
        static ServiceResult<(string?, string?)> Fail(ServiceError error) =>
            ServiceResult<(string?, string?)>.Failure(error);

        if (intent.Email is null)
            return Fail(GoogleEmailNotVerified);

        var (read, idp) = await SendAsync(HttpMethod.Get, $"/v2/idps/{Uri.EscapeDataString(page.GoogleIdpId!)}", null, ct);
        if (!read) return Fail(IdentityProviderUnavailable);
        var options = idp?["idp"]?["config"]?["options"];
        bool Allows(string option) => options?[option]?.GetValue<bool>() == true;

        var (searched, found) = await SearchByAddressAsync(intent.Email, ct);
        if (!searched) return Fail(IdentityProviderUnavailable);

        if (found?["result"] is JsonArray { Count: > 0 } existing)
        {
            var withPassword = new List<string>();
            foreach (var id in existing.Select(u => u?["userId"]?.GetValue<string>()).OfType<string>())
                if ((await ReadAuthMethodsAsync(id, ct))?.Contains(PasswordMethod) == true)
                    withPassword.Add(id);

            if (Allows("isLinkingAllowed") && withPassword.Count == 1) return
                ServiceResult<(string?, string?)>.Success((withPassword[0], null));

            logger.LogWarning(
                "A Google identity matches {Count} accounts, {WithPassword} with a password: not linkable from the page.",
                existing.Count, withPassword.Count);
            return Fail(ServiceError.Conflict(
                ProblemCode.GoogleAccountNotLinkable,
                "An account with this address exists and cannot be linked to Google from here.",
                new Dictionary<string, object?> { ["email"] = intent.Email }));
        }

        if (!Allows("isCreationAllowed") || !Allows("isAutoCreation"))
            return Fail(Refusal(
                ProblemCode.GoogleAccountUnknown,
                "No account matches this Google identity, and the provider does not allow creating one."));

        // Created in the login client's own organization, the only one today. It gets
        // no membership: until an invite on this address is claimed, every endpoint
        // but /api/me answers 403 (ADR-0030).
        var (made, user) = await SendAsync(HttpMethod.Post, "/v2/users/human", new
        {
            username = intent.Email,
            profile = new { givenName = intent.GivenName, familyName = intent.FamilyName },
            // Google's verification is what lets the invite be claimed by address.
            email = new { email = intent.Email, isVerified = true },
            idpLinks = new[] { intent.Link }
        }, ct);

        if (!made || user?["userId"]?.GetValue<string>() is not { } createdId)
        {
            logger.LogError("Zitadel refused to create a user from Google: {Payload}", user?.ToJsonString());
            return Fail(IdentityProviderUnavailable);
        }

        logger.LogInformation("User {UserId} created from a Google sign-in.", createdId);
        return ServiceResult<(string?, string?)>.Success((null, createdId));
    }

    /// <summary>
    /// By address, and by login name too: a user may be called by an address that is not
    /// their mailbox, and a new one could not take that name.
    /// </summary>
    private Task<Reply> SearchByAddressAsync(string email, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, "/v2/users", new
        {
            query = new { limit = 10 },
            queries = new object[]
            {
                new
                {
                    orQuery = new
                    {
                        queries = new object[]
                        {
                            new { emailQuery = new { emailAddress = email, method = "TEXT_QUERY_METHOD_EQUALS_IGNORE_CASE" } },
                            new { loginNameQuery = new { loginName = email, method = "TEXT_QUERY_METHOD_EQUALS_IGNORE_CASE" } }
                        }
                    }
                }
            }
        }, ct);

    /// <summary>Three seconds in all: normally one retry is enough.</summary>
    private const int NewUserRetries = 12;
    private static readonly TimeSpan NewUserRetryDelay = TimeSpan.FromMilliseconds(250);

    private sealed record IdpLink(string IdpId, string UserId, string UserName);

    /// <param name="LinkedUserId">The account already linked to this Google identity, if any.</param>
    /// <param name="Email">Null unless Google itself vouches for the address.</param>
    private sealed record GoogleIntent(
        string? LinkedUserId, string? Email, string GivenName, string FamilyName, IdpLink Link);

    /// <summary>The verified outcome of the trip to Google, or null when the intent is not usable.</summary>
    private async Task<GoogleIntent?> ReadGoogleIntentAsync(string intentId, string intentToken, CancellationToken ct)
    {
        var (ok, payload) = await SendAsync(
            HttpMethod.Post,
            $"/v2/idp_intents/{Uri.EscapeDataString(intentId)}",
            new { idpIntentToken = intentToken },
            ct);

        var info = payload?["idpInformation"];
        // The provider is checked, not assumed: an intent opened against another one
        // is genuine too, and proves something else.
        if (!ok || page.GoogleIdpId is null
            || info?["idpId"]?.GetValue<string>() != page.GoogleIdpId
            || info["userId"]?.GetValue<string>() is not { Length: > 0 } googleId)
        {
            logger.LogWarning("Google intent {IntentId} is not usable: {ErrorId}", intentId, ErrorId(payload));
            return null;
        }

        var human = payload!["addHumanUser"];
        var address = human?["email"]?["email"]?.GetValue<string>();
        var verified = human?["email"]?["isVerified"]?.GetValue<bool>() == true;
        var email = verified && !string.IsNullOrWhiteSpace(address) ? address.Trim() : null;

        // Zitadel requires both names; a Google account need not have a family name.
        string Name(string part) =>
            human?["profile"]?[part]?.GetValue<string>() is { } value && !string.IsNullOrWhiteSpace(value)
                ? value
                : email?.Split('@')[0] ?? googleId;

        var linked = payload["userId"]?.GetValue<string>();
        return new GoogleIntent(
            string.IsNullOrEmpty(linked) ? null : linked,
            email,
            Name("givenName"),
            Name("familyName"),
            new IdpLink(page.GoogleIdpId, googleId, email ?? googleId));
    }

    private static readonly ServiceError SignInExpired =
        Refusal(ProblemCode.SignInExpired, "The sign-in has expired. Start again from the application.");

    private static readonly ServiceError GoogleEmailNotVerified =
        Refusal(ProblemCode.GoogleEmailNotVerified, "Google did not verify this email address.");

    private static readonly ServiceError GoogleUnavailable =
        Refusal(ProblemCode.GoogleSignInUnavailable, "Google sign-in is not available.");

    private static readonly ServiceError IdentityProviderUnavailable =
        ServiceError.Failure("The identity provider could not complete the request.");

    private static ServiceError PasswordRejected(string reason) => ServiceError.Conflict(
        ProblemCode.PasswordRejected,
        $"The new password was refused: {reason}.",
        new Dictionary<string, object?> { ["reason"] = reason });

    /// <summary>
    /// The first policy rule a password Zitadel has just refused does not meet, or
    /// null when it meets them all (or the policy cannot be read).
    /// </summary>
    /// <remarks>
    /// Only ever explains a refusal, never decides one: Zitadel stays the judge, so
    /// a policy it reads differently costs a vague sentence, not a good password.
    /// Asked of the published policy because the refusal itself names the rule only
    /// through an internal error id, which any release may change.
    /// </remarks>
    private async Task<string?> FindBrokenRuleAsync(string password, CancellationToken ct)
    {
        var read = await GetPasswordPolicyAsync(ct);
        if (read.IsFailure)
        {
            logger.LogWarning("The password policy could not be read: a refused password goes unexplained.");
            return null;
        }

        var policy = read.Value;

        // Counted as Zitadel does: length in bytes, letters and digits in ASCII only,
        // and anything else — an accented letter included — is a symbol.
        if (Encoding.UTF8.GetByteCount(password) < policy.MinLength) return "tooShort";
        if (policy.RequiresUppercase && !password.Any(char.IsAsciiLetterUpper)) return "uppercase";
        if (policy.RequiresLowercase && !password.Any(char.IsAsciiLetterLower)) return "lowercase";
        if (policy.RequiresNumber && !password.Any(char.IsAsciiDigit)) return "number";
        if (policy.RequiresSymbol && password.All(char.IsAsciiLetterOrDigit)) return "symbol";
        return null;
    }

    /// <summary>Zitadel's own error id, the only stable part of a refusal.</summary>
    private static string? ErrorId(JsonNode? payload) =>
        (payload?["details"] as JsonArray)?
            .Select(d => d?["id"]?.GetValue<string>())
            .FirstOrDefault(id => !string.IsNullOrEmpty(id));

    /// <summary>Exchanges a verified session for the callback URL that carries the authorization code.</summary>
    private async Task<ServiceResult<LoginOutcome>> FinaliseAsync(
        string authRequestId,
        PendingLoginSession session,
        CancellationToken ct)
    {
        var (ok, payload) = await SendAsync(
            HttpMethod.Post,
            $"/v2/oidc/auth_requests/{Uri.EscapeDataString(authRequestId)}",
            new { session = new { sessionId = session.SessionId, sessionToken = session.SessionToken } },
            ct);

        if (!ok)
        {
            logger.LogWarning("Zitadel refused to finalise auth request {AuthRequestId}: {Payload}",
                authRequestId, payload?.ToJsonString());

            return ServiceResult<LoginOutcome>.Failure(SignInExpired);
        }

        var callbackUrl = payload?["callbackUrl"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(callbackUrl))
            return ServiceResult<LoginOutcome>.Failure(
                ServiceError.Failure("Zitadel returned no callback URL."));

        return ServiceResult<LoginOutcome>.Success(new LoginOutcome
        {
            Result = new LoginResultDto { Step = LoginStep.Completed, CallbackUrl = callbackUrl }
        });
    }

    private async Task<string?> ReadVerifiedUserIdAsync(string sessionId, CancellationToken ct)
    {
        var (ok, payload) = await SendAsync(
            HttpMethod.Get, $"/v2/sessions/{Uri.EscapeDataString(sessionId)}", null, ct);

        return ok ? payload?["session"]?["factors"]?["user"]?["id"]?.GetValue<string>() : null;
    }

    private async Task<bool> IsPasswordChangeRequiredAsync(string userId, CancellationToken ct)
    {
        var (ok, payload) = await SendAsync(
            HttpMethod.Get, $"/v2/users/{Uri.EscapeDataString(userId)}", null, ct);

        return ok && payload?["user"]?["human"]?["passwordChangeRequired"]?.GetValue<bool>() == true;
    }

    private async Task<bool> HasSecondFactorAsync(string userId, CancellationToken ct)
    {
        var methods = await ReadAuthMethodsAsync(userId, ct);

        // Unreadable factors are treated as "there might be one": the safe answer
        // to "is one proof enough to authenticate them?" is no.
        //
        // A linked provider is a FIRST factor, like the password. Counting it as a
        // second one would lock every account linked to Google out of both.
        return methods is null
               || methods.Any(m => m is not (PasswordMethod or "AUTHENTICATION_METHOD_TYPE_IDP"
                   or "AUTHENTICATION_METHOD_TYPE_UNSPECIFIED"));
    }

    private const string PasswordMethod = "AUTHENTICATION_METHOD_TYPE_PASSWORD";

    /// <summary>How this user can authenticate, or null when Zitadel would not say.</summary>
    private async Task<IReadOnlyList<string>?> ReadAuthMethodsAsync(string userId, CancellationToken ct)
    {
        var (ok, payload) = await SendAsync(
            HttpMethod.Get, $"/v2/users/{Uri.EscapeDataString(userId)}/authentication_methods", null, ct);

        if (!ok) return null;

        return payload?["authMethodTypes"] is JsonArray methods
            ? [.. methods.Select(m => m?.GetValue<string>()).OfType<string>()]
            : [];
    }

    private ServiceResult<LoginOutcome> CredentialFailure(string loginName, JsonNode? payload)
    {
        var raw = payload?.ToJsonString() ?? "<empty>";
        logger.LogInformation("Failed sign-in for {LoginName}: {Payload}", loginName, raw);

        if (LockoutErrorIds.Any(id => raw.Contains(id, StringComparison.Ordinal)))
            return ServiceResult<LoginOutcome>.Failure(Refusal(
                ProblemCode.AccountLocked,
                "This account is temporarily locked after too many failed attempts."));

        return ServiceResult<LoginOutcome>.Failure(InvalidCredentials);
    }

    /// <summary>What came back. <c>Status</c> is null when nothing did.</summary>
    private readonly record struct Reply(bool Ok, JsonNode? Payload, HttpStatusCode? Status)
    {
        /// <summary>
        /// Zitadel understood and said no — as opposed to being unreachable, broken,
        /// or refusing OUR credential, none of which is about what the user typed.
        /// </summary>
        public bool IsRefusal =>
            !Ok && Status is { } s && (int)s is >= 400 and < 500
            && s is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests);

        public void Deconstruct(out bool ok, out JsonNode? payload) => (ok, payload) = (Ok, Payload);
    }

    /// <summary>
    /// One call against Zitadel. Never throws on an HTTP status: every caller here
    /// has to translate a refusal into a <see cref="ServiceResult{T}"/> anyway, and
    /// exceptions would route a routine wrong password through the global handler
    /// as a 500.
    /// </summary>
    private async Task<Reply> SendAsync(
        HttpMethod method,
        string path,
        object? body,
        CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null) request.Content = JsonContent.Create(body, options: JsonOptions);

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, ct);
        }
        catch (HttpRequestException e)
        {
            logger.LogError(e, "Zitadel {Method} {Path} could not be reached", method, path);
            return new Reply(false, null, null);
        }

        using (response)
        {
            var raw = await response.Content.ReadAsStringAsync(ct);
            JsonNode? payload = null;

            if (!string.IsNullOrWhiteSpace(raw))
            {
                try { payload = JsonNode.Parse(raw); }
                catch (JsonException) { /* a non-JSON body is a refusal we cannot read further */ }
            }

            if (!response.IsSuccessStatusCode && response.StatusCode == HttpStatusCode.Unauthorized)
                logger.LogError(
                    "Zitadel rejected the login client's token on {Method} {Path}. The PAT in " +
                    "Zitadel:LoginClientToken is missing, expired, or lacks IAM_LOGIN_CLIENT.",
                    method, path);

            return new Reply(response.IsSuccessStatusCode, payload, response.StatusCode);
        }
    }
}
