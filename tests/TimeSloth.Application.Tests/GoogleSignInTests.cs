using System.Net;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using TimeSloth.Common.Results;
using TimeSloth.Http.Auth;
using TimeSloth.Services.Identity.Login;

namespace TimeSloth.Application.Tests;

// Google sign-in (ADR-0031, amended). What matters: an address alone never opens or
// links an account, the return trip only counts in the browser that started it, and
// nothing here gives a role.
public class GoogleSignInTests
{
    private const string AuthRequest = "V2_ar";
    private const string ReadAuthRequest = "GET /v2/oidc/auth_requests/V2_ar";
    private const string Finalise = "POST /v2/oidc/auth_requests/V2_ar";
    private const string LoginSettings = "GET /v2/settings/login";
    private const string StartIntent = "POST /v2/idp_intents";
    private const string ReadIntent = "POST /v2/idp_intents/i1";
    private const string Provider = "GET /v2/idps/g1";
    private const string Search = "POST /v2/users";
    private const string Create = "POST /v2/users/human";
    private const string Sessions = "POST /v2/sessions";
    private const string Link = "POST /v2/users/u1/links";
    private const string Methods = "GET /v2/users/u1/authentication_methods";
    private const string User = "GET /v2/users/u1";

    private const string PasswordOnly = """{"authMethodTypes":["AUTHENTICATION_METHOD_TYPE_PASSWORD"]}""";
    private const string PasswordAndPasskey =
        """{"authMethodTypes":["AUTHENTICATION_METHOD_TYPE_PASSWORD","AUTHENTICATION_METHOD_TYPE_PASSKEY"]}""";
    private const string AllAllowed =
        """{"idp":{"id":"g1","config":{"options":{"isLinkingAllowed":true,"isCreationAllowed":true,"isAutoCreation":true}}}}""";
    private const string OneUser = """{"result":[{"userId":"u1"}]}""";

    private static readonly LoginPageSettings Page = LoginPageSettings.From("https://app.example.test", "g1");
    private static readonly GoogleLinkCandidate Candidate = new() { IntentId = "i1", IntentToken = "t1", UserId = "u1" };

    private static string Intent(string? linkedTo = null, bool verified = true, string idp = "g1") => $$$"""
        {"idpInformation":{"idpId":"{{{idp}}}","userId":"google-1","userName":"anna@example.test"},
         "userId":"{{{linkedTo}}}",
         "addHumanUser":{"profile":{"givenName":"Anna"},"email":{"email":"anna@example.test","isVerified":{{{(verified ? "true" : "false")}}} } }}
        """;

    /// <summary>A Google identity nobody is linked to, whose address nobody has.</summary>
    private static ZitadelStub Zitadel(string? linkedTo = null) => new ZitadelStub()
        .Answers(ReadAuthRequest, """{"authRequest":{"id":"V2_ar"}}""")
        .Answers(LoginSettings, """{"settings":{"allowExternalIdp":true}}""")
        .Answers(StartIntent, """{"authUrl":"https://accounts.google.test/o"}""")
        .Answers(ReadIntent, Intent(linkedTo))
        .Answers(Provider, AllAllowed)
        .Answers(Search, """{"details":{}}""")
        .Answers(Create, """{"userId":"u1"}""")
        .Answers(Sessions, """{"sessionId":"s1","sessionToken":"st1"}""")
        .Answers("GET /v2/sessions/s1", """{"session":{"factors":{"user":{"id":"u1"}}}}""")
        .Answers(Methods, """{"authMethodTypes":["AUTHENTICATION_METHOD_TYPE_IDP"]}""")
        .Answers(User, """{"user":{"human":{}}}""")
        .Answers(Link, "{}")
        .Answers(Finalise, """{"callbackUrl":"https://app.example.test/auth/callback?code=c"}""");

    private static Task<ServiceResult<LoginOutcome>> Complete(ZitadelStub zitadel) =>
        zitadel.Service(page: Page).CompleteGoogleSignInAsync(AuthRequest, "i1", "t1");

    // --- start ---

    [Fact]
    public async Task ComesBackToOurOwnPageWhateverTheOutcome()
    {
        var zitadel = Zitadel();

        var started = await zitadel.Service(page: Page).StartGoogleSignInAsync(AuthRequest);

        started.Value.AuthUrl.Should().Be("https://accounts.google.test/o");
        var body = zitadel.Calls.Single(c => c.Path == "/v2/idp_intents").Body!;
        body["idpId"]!.GetValue<string>().Should().Be("g1");
        foreach (var url in new[] { "successUrl", "failureUrl" })
            body["urls"]![url]!.GetValue<string>()
                .Should().Be("https://app.example.test/login?authRequest=V2_ar&provider=google");
    }

    [Fact]
    public async Task IsUnavailableWhenNotConfigured()
    {
        var zitadel = Zitadel();

        (await zitadel.Service().StartGoogleSignInAsync(AuthRequest)).Error!.Code
            .Should().Be(ProblemCode.GoogleSignInUnavailable);
        zitadel.Calls.Should().BeEmpty();
    }

    [Theory]
    [InlineData("""{"settings":{"allowExternalIdp":false}}""")]
    [InlineData("""{"settings":{}}""")]
    public async Task HonoursALoginPolicyWithoutExternalProviders(string settings)
    {
        var zitadel = Zitadel().Answers(LoginSettings, settings);

        (await zitadel.Service(page: Page).StartGoogleSignInAsync(AuthRequest)).Error!.Code
            .Should().Be(ProblemCode.GoogleSignInUnavailable);
        zitadel.Paths.Should().NotContain(StartIntent);
    }

    [Fact]
    public async Task ADeadAuthRequestIsFoundBeforeTheTrip()
    {
        var zitadel = Zitadel().Refuses(ReadAuthRequest, "X", HttpStatusCode.NotFound);

        (await zitadel.Service(page: Page).StartGoogleSignInAsync(AuthRequest)).Error!.Code
            .Should().Be(ProblemCode.SignInExpired);
        zitadel.Paths.Should().NotContain(StartIntent);
    }

    // --- return ---

    [Fact]
    public async Task ALinkedAccountSignsIn()
    {
        var zitadel = Zitadel(linkedTo: "u1");

        var outcome = await Complete(zitadel);

        outcome.Value.Result.Step.Should().Be(LoginStep.Completed);
        zitadel.Paths.Should().NotContain([Search, Create, Link]);
        var checks = zitadel.Calls.Single(c => c.Path == "/v2/sessions").Body!["checks"]!;
        checks["idpIntent"]!["idpIntentToken"]!.GetValue<string>().Should().Be("t1");
        checks["password"].Should().BeNull();
    }

    [Fact]
    public async Task AnUnknownPersonGetsAnAccountAndNothingElse()
    {
        var zitadel = Zitadel();

        (await Complete(zitadel)).Value.Result.Step.Should().Be(LoginStep.Completed);

        var body = zitadel.Calls.Single(c => c.Path == "/v2/users/human").Body!;
        body["username"]!.GetValue<string>().Should().Be("anna@example.test");
        body["email"]!["isVerified"]!.GetValue<bool>().Should().BeTrue();
        // Zitadel wants a family name; Google does not always have one.
        body["profile"]!["familyName"]!.GetValue<string>().Should().Be("anna");
        body["idpLinks"]![0]!["userId"]!.GetValue<string>().Should().Be("google-1");
        // No password, no grant, no role: access is a membership, and that is ours.
        body.AsObject().Select(p => p.Key).Should().BeEquivalentTo("username", "profile", "email", "idpLinks");
    }

    // Zitadel answers "user could not be found" for a moment after creating it.
    // Seen only in a real browser flow, where nothing pauses in between.
    [Fact]
    public async Task ANewAccountIsWaitedForUntilZitadelSeesIt()
    {
        var zitadel = Zitadel().RefusesOnce(Sessions);

        (await Complete(zitadel)).Value.Result.Step.Should().Be(LoginStep.Completed);
        zitadel.Paths.Count(p => p == Sessions).Should().Be(2);
        zitadel.Paths.Count(p => p == Create).Should().Be(1);
    }

    [Theory]
    [InlineData("isCreationAllowed")]
    [InlineData("isAutoCreation")]
    public async Task CreatesNobodyWhenTheProviderForbidsIt(string off)
    {
        var zitadel = Zitadel().Answers(Provider, AllAllowed.Replace($"\"{off}\":true", $"\"{off}\":false"));

        (await Complete(zitadel)).Error!.Code.Should().Be(ProblemCode.GoogleAccountUnknown);
        zitadel.Paths.Should().NotContain(Create);
    }

    [Fact]
    public async Task AnUnverifiedAddressIsRefusedBeforeAnyLookup()
    {
        var zitadel = Zitadel().Answers(ReadIntent, Intent(verified: false));

        (await Complete(zitadel)).Error!.Code.Should().Be(ProblemCode.GoogleEmailNotVerified);
        zitadel.Paths.Should().Equal(ReadIntent);
    }

    // The rule of the slice, even with the provider's own auto-linking on.
    [Fact]
    public async Task AnExistingAccountIsNeverLinkedByAddressAlone()
    {
        var zitadel = Zitadel()
            .Answers(Search, OneUser)
            .Answers(Methods, PasswordOnly)
            .Answers(Provider, AllAllowed.Replace("\"isAutoCreation\"", "\"autoLinking\":\"AUTO_LINKING_OPTION_EMAIL\",\"isAutoCreation\""));

        var outcome = (await Complete(zitadel)).Value;

        outcome.Result.Step.Should().Be(LoginStep.GoogleLinkRequired);
        outcome.Result.Email.Should().Be("anna@example.test");
        outcome.Result.CallbackUrl.Should().BeNull();
        outcome.GoogleLink.Should().Be(Candidate);
        zitadel.Paths.Should().NotContain([Link, Create, Sessions, Finalise]);
    }

    [Fact]
    public async Task AnAccountThatCannotProveItselfIsNotLinkable()
    {
        const string methodsOfU2 = "GET /v2/users/u2/authentication_methods";
        var twoWithPassword = Zitadel()
            .Answers(Search, """{"result":[{"userId":"u1"},{"userId":"u2"}]}""")
            .Answers(Methods, PasswordOnly).Answers(methodsOfU2, PasswordOnly);
        var withoutPassword = Zitadel().Answers(Search, OneUser);
        var linkingOff = Zitadel()
            .Answers(Search, OneUser).Answers(Methods, PasswordOnly)
            .Answers(Provider, AllAllowed.Replace("\"isLinkingAllowed\":true,", ""));

        foreach (var zitadel in new[] { twoWithPassword, withoutPassword, linkingOff })
        {
            var error = (await Complete(zitadel)).Error!;
            error.Code.Should().Be(ProblemCode.GoogleAccountNotLinkable);
            error.Args!["email"].Should().Be("anna@example.test");
            zitadel.Paths.Should().NotContain([Create, Sessions]);
        }
    }

    [Fact]
    public async Task AnIntentOfAnotherProviderProvesNothing()
    {
        var zitadel = Zitadel().Answers(ReadIntent, Intent(linkedTo: "u1", idp: "other"));

        (await Complete(zitadel)).Error!.Code.Should().Be(ProblemCode.SignInExpired);
        zitadel.Paths.Should().NotContain(Sessions);
    }

    [Fact]
    public async Task AWrongTokenOrASpentIntentStartsOver()
    {
        (await Complete(Zitadel().Refuses(ReadIntent, "X", HttpStatusCode.Forbidden)))
            .Error!.Code.Should().Be(ProblemCode.SignInExpired);
        (await Complete(Zitadel("u1").Refuses(Sessions, "X")))
            .Error!.Code.Should().Be(ProblemCode.SignInExpired);
    }

    [Fact]
    public async Task ASecondFactorStopsGoogleToo()
    {
        var zitadel = Zitadel("u1").Answers(Methods, PasswordAndPasskey);

        (await Complete(zitadel)).Value.Result.Step.Should().Be(LoginStep.AdditionalFactorRequired);
        zitadel.Paths.Should().NotContain(Finalise);
    }

    // --- link ---

    private static Task<ServiceResult<LoginOutcome>> LinkWith(ZitadelStub zitadel) =>
        zitadel.Service(page: Page).LinkGoogleAsync(AuthRequest, Candidate, "pw");

    [Fact]
    public async Task ThePasswordLinksGoogleAndSignsIn()
    {
        var zitadel = Zitadel().Answers(Methods, PasswordOnly);

        (await LinkWith(zitadel)).Value.Result.Step.Should().Be(LoginStep.Completed);

        zitadel.Calls.Single(c => c.Path == "/v2/users/u1/links").Body!["idpLink"]!["userId"]!
            .GetValue<string>().Should().Be("google-1");
    }

    [Fact]
    public async Task AWrongPasswordLinksNothing()
    {
        var zitadel = Zitadel().Refuses(Sessions, "COMMAND-3M0fs");

        (await LinkWith(zitadel)).Error!.Code.Should().Be(ProblemCode.InvalidCredentials);
        zitadel.Paths.Should().NotContain([Link, Finalise]);
    }

    // The password alone does not prove this account, so it must not add a way in.
    [Fact]
    public async Task ASecondFactorPreventsTheLinkItself()
    {
        var zitadel = Zitadel().Answers(Methods, PasswordAndPasskey);

        (await LinkWith(zitadel)).Value.Result.Step.Should().Be(LoginStep.AdditionalFactorRequired);
        zitadel.Paths.Should().NotContain([Link, Finalise]);
    }

    [Fact]
    public async Task AMandatoryPasswordChangeStillComesFirst()
    {
        var zitadel = Zitadel()
            .Answers(Methods, PasswordOnly)
            .Answers(User, """{"user":{"human":{"passwordChangeRequired":true}}}""");

        var outcome = (await LinkWith(zitadel)).Value;

        outcome.Result.Step.Should().Be(LoginStep.PasswordChangeRequired);
        outcome.Session.Should().NotBeNull();
        zitadel.Paths.Should().NotContain(Finalise);
    }

    // --- password sign-in, after linking ---

    // Google is a first factor. Counted as a second one, it would lock every linked
    // account out of its own password.
    [Fact]
    public async Task ALinkedAccountStillSignsInWithItsPassword()
    {
        var zitadel = Zitadel().Answers(Methods,
            """{"authMethodTypes":["AUTHENTICATION_METHOD_TYPE_PASSWORD","AUTHENTICATION_METHOD_TYPE_IDP"]}""");

        (await zitadel.Service(page: Page).SignInAsync(AuthRequest, "anna", "pw")).Value.Result.Step
            .Should().Be(LoginStep.Completed);
    }

    [Theory]
    [InlineData("AUTHENTICATION_METHOD_TYPE_PASSKEY")]
    [InlineData("AUTHENTICATION_METHOD_TYPE_OTP_EMAIL")]
    [InlineData("AUTHENTICATION_METHOD_TYPE_FROM_THE_FUTURE")]
    public async Task AnyOtherMethodIsASecondFactor(string method)
    {
        var zitadel = Zitadel().Answers(Methods, $$"""{"authMethodTypes":["{{method}}"]}""");

        (await zitadel.Service(page: Page).SignInAsync(AuthRequest, "anna", "pw")).Value.Result.Step
            .Should().Be(LoginStep.AdditionalFactorRequired);
    }

    // --- from an invitation (ADR-0042) ---

    [Fact]
    public async Task AnInvitation_IsForOneAddress_AndAnotherOneCreatesNothing()
    {
        var zitadel = Zitadel();

        var error = (await zitadel.Service(page: Page)
            .CompleteGoogleSignInAsync(AuthRequest, "i1", "t1", "marco@example.test")).Error!;

        error.Code.Should().Be(ProblemCode.InvitationAddressMismatch);
        error.Args.Should().Contain("invited", "marco@example.test").And.Contain("used", "anna@example.test");
        zitadel.Paths.Should().NotContain([Search, Create, Sessions, Link]);
    }

    [Fact]
    public async Task TheInvitedAddress_SignsIn_WhateverItsCase() =>
        (await Zitadel().Service(page: Page).CompleteGoogleSignInAsync(AuthRequest, "i1", "t1", "Anna@Example.test"))
            .Value.Result.Step.Should().Be(LoginStep.Completed);

    // The address travels in the encrypted cookie: the page never says who was invited.
    [Fact]
    public async Task TheInvitedAddress_IsRememberedAcrossTheTrip()
    {
        var zitadel = Zitadel();
        var keys = new EphemeralDataProtectionProvider();
        var started = Controller(zitadel, keys, invitations: new InvitationFor("marco@example.test"));
        await started.StartGoogleAsync(
            new StartGoogleSignInRequestDto { AuthRequestId = AuthRequest, InvitationToken = "t" }, default);

        var returned = await Controller(zitadel, keys, GoogleCookieOf(started)).CompleteGoogleAsync(Return, default);

        ProblemOf(returned).Type.Should().Be("urn:timesloth:problem:invitation-address-mismatch");
    }

    private sealed class InvitationFor(string email) : IInvitationAccessService
    {
        public Task<ServiceResult<InvitationDto>> OpenAsync(string token, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<ServiceResult<string>> GetInvitedAddressAsync(string token, CancellationToken ct = default) =>
            Task.FromResult(ServiceResult<string>.Success(email));

        public Task<ServiceResult<LoginOutcome>> AcceptAsync(AcceptInvitationRequestDto dto, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    // --- the browser that started it ---

    private static LoginController Controller(ZitadelStub zitadel, IDataProtectionProvider keys, string? cookies = null,
        IInvitationAccessService? invitations = null)
    {
        var http = new DefaultHttpContext();
        if (cookies is not null) http.Request.Headers.Cookie = cookies;
        return new LoginController(
            zitadel.Service(page: Page), invitations!, new PasswordResetQueue(TimeProvider.System), Page,
            new PendingLoginSessionCookie(keys), new PendingGoogleSignInCookie(keys))
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };
    }

    private static string GoogleCookieOf(LoginController controller) =>
        controller.Response.Headers.SetCookie.Single(c => c!.StartsWith(PendingGoogleSignInCookie.CookieName))!.Split(';')[0];

    private static ProblemDetails ProblemOf(IActionResult result) =>
        ((ObjectResult)result).Value.Should().BeAssignableTo<ProblemDetails>().Subject;

    private static readonly CompleteGoogleSignInRequestDto Return =
        new() { AuthRequestId = AuthRequest, IntentId = "i1", IntentToken = "t1" };

    // Otherwise a return address mailed to somebody signs them in as its sender.
    [Fact]
    public async Task AReturnTripStartedElsewhereIsRefused()
    {
        var zitadel = Zitadel("u1");
        var keys = new EphemeralDataProtectionProvider();

        var result = await Controller(zitadel, keys).CompleteGoogleAsync(Return, default);
        ProblemOf(result).Type.Should().Be("urn:timesloth:problem:sign-in-expired");

        var started = Controller(zitadel, keys);
        await started.StartGoogleAsync(new StartGoogleSignInRequestDto { AuthRequestId = AuthRequest }, default);
        var other = await Controller(zitadel, keys, GoogleCookieOf(started))
            .CompleteGoogleAsync(Return with { AuthRequestId = "V2_other" }, default);
        ProblemOf(other).Type.Should().Be("urn:timesloth:problem:sign-in-expired");

        zitadel.Paths.Should().NotContain(ReadIntent);
    }

    [Fact]
    public async Task LinkingNeedsAReturnThatAskedForIt()
    {
        var zitadel = Zitadel().Answers(Search, OneUser).Answers(Methods, PasswordOnly);
        var keys = new EphemeralDataProtectionProvider();
        var link = new LinkGoogleRequestDto { AuthRequestId = AuthRequest, Password = "pw" };

        var started = Controller(zitadel, keys);
        await started.StartGoogleAsync(new StartGoogleSignInRequestDto { AuthRequestId = AuthRequest }, default);
        var tooEarly = await Controller(zitadel, keys, GoogleCookieOf(started)).LinkGoogleAsync(link, default);
        ProblemOf(tooEarly).Type.Should().Be("urn:timesloth:problem:sign-in-expired");

        var returned = Controller(zitadel, keys, GoogleCookieOf(started));
        var asked = (OkObjectResult)await returned.CompleteGoogleAsync(Return, default);
        // The page learns the address and nothing it could replay.
        asked.Value.Should().Be(new LoginResultDto { Step = LoginStep.GoogleLinkRequired, Email = "anna@example.test" });

        var linked = Controller(zitadel, keys, GoogleCookieOf(returned));
        ((LoginResultDto)((OkObjectResult)await linked.LinkGoogleAsync(link, default)).Value!).Step
            .Should().Be(LoginStep.Completed);
        GoogleCookieOf(linked).Should().Be($"{PendingGoogleSignInCookie.CookieName}=");
    }
}
