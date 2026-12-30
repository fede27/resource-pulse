using System.Net;
using TimeSloth.Common.Results;
using TimeSloth.Domain.Access;
using TimeSloth.Domain.Tenancy;
using TimeSloth.Persistence.Tenancy;
using TimeSloth.Services.Access;
using TimeSloth.Services.Identity.Login;

namespace TimeSloth.Application.Tests;

// The invitation link (ADR-0042): whoever holds it may create the account of the invited
// address and nothing else. It opens no existing account and enters no tenant.
public class InvitationAccessTests
{
    private const string Token = "token-1";
    private const string AuthRequest = "V2_ar";
    private const string ReadAuthRequest = "GET /v2/oidc/auth_requests/V2_ar";
    private const string Finalise = "POST /v2/oidc/auth_requests/V2_ar";
    private const string Search = "POST /v2/users";
    private const string Create = "POST /v2/users/human";
    private const string Sessions = "POST /v2/sessions";

    private static readonly DateTime Now = new(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Locator(InvitationLocation? invitation) : IMembershipLocator
    {
        public Task<MembershipLocation?> FindBySubjectAsync(string userSub, CancellationToken ct = default) =>
            throw new InvalidOperationException();

        public Task<MembershipLocation?> FindPendingInviteAsync(string verifiedEmail, CancellationToken ct = default) =>
            throw new InvalidOperationException();

        public Task<InvitationLocation?> FindInvitationAsync(string tokenHash, CancellationToken ct = default) =>
            Task.FromResult(tokenHash == InviteToken.Hash(Token) ? invitation : null);
    }

    private static readonly InvitationLocation Valid = new(
        "Acme", TenantStatus.Active, "anna@acme.it", AppRole.Planner, IsPending: true, Now.AddDays(1));

    private static ZitadelStub Zitadel() => new ZitadelStub()
        .Answers(ReadAuthRequest, """{"authRequest":{"id":"V2_ar"}}""")
        .Answers(Search, """{"details":{}}""")
        .Answers(Create, """{"userId":"u1"}""")
        .Answers(Sessions, """{"sessionId":"s1","sessionToken":"st1"}""")
        .Answers("GET /v2/sessions/s1", """{"session":{"factors":{"user":{"id":"u1"}}}}""")
        .Answers("GET /v2/settings/password/complexity", """{"settings":{"minLength":"8","requiresNumber":true}}""")
        .Answers(Finalise, """{"callbackUrl":"https://app.example.test/auth/callback?code=c"}""");

    private static InvitationAccessService Service(ZitadelStub zitadel, InvitationLocation? invitation) =>
        new(new Locator(invitation), zitadel.Service(), new Clock());

    private static AcceptInvitationRequestDto Accept(string password = "correct horse 1", string token = Token) => new()
    {
        Token = token, AuthRequestId = AuthRequest, GivenName = " Anna ", FamilyName = "Verdi", Password = password
    };

    [Theory]
    [InlineData("""{"details":{}}""", false)]
    [InlineData("""{"result":[{"userId":"u9"}]}""", true)]
    public async Task TheWelcomePage_SaysWhereAndWhetherThereIsAlreadyAnAccount(string users, bool hasAccount)
    {
        var opened = (await Service(Zitadel().Answers(Search, users), Valid).OpenAsync(Token)).Value;

        opened.Should().Be(new InvitationDto
        {
            Organization = "Acme", Email = "anna@acme.it", Role = AppRole.Planner, HasAccount = hasAccount
        });
    }

    public static TheoryData<InvitationLocation?, ProblemCode> Unusable() => new()
    {
        { null, ProblemCode.InvitationLinkInvalid },
        { Valid with { TenantStatus = TenantStatus.Suspended }, ProblemCode.InvitationLinkInvalid },
        { Valid with { ExpiresAt = Now }, ProblemCode.InvitationLinkExpired },
        { Valid with { IsPending = false }, ProblemCode.InvitationLinkUsed },
        // Accepted wins: "ask for a new link" would be the wrong advice.
        { Valid with { IsPending = false, ExpiresAt = Now.AddDays(-1) }, ProblemCode.InvitationLinkUsed },
    };

    [Theory]
    [MemberData(nameof(Unusable))]
    public async Task ALinkThatDoesNotHold_CreatesNothing(InvitationLocation? invitation, ProblemCode expected)
    {
        var zitadel = Zitadel();
        var service = Service(zitadel, invitation);

        (await service.OpenAsync(Token)).Error!.Code.Should().Be(expected);
        (await service.GetInvitedAddressAsync(Token)).Error!.Code.Should().Be(expected);
        (await service.AcceptAsync(Accept())).Error!.Code.Should().Be(expected);

        zitadel.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task AWrongToken_IsNoInvitation() =>
        (await Service(Zitadel(), Valid).AcceptAsync(Accept(token: "other"))).Error!.Code
            .Should().Be(ProblemCode.InvitationLinkInvalid);

    [Fact]
    public async Task ChoosingAPassword_CreatesTheInvitedAccountAndSignsItIn()
    {
        // A user just created is not found for a moment.
        var zitadel = Zitadel().RefusesOnce(Sessions);

        var outcome = (await Service(zitadel, Valid).AcceptAsync(Accept())).Value;

        outcome.Result.Step.Should().Be(LoginStep.Completed);
        outcome.Result.CallbackUrl.Should().Contain("code=c");
        var body = zitadel.Calls.Single(c => c.Path == "/v2/users/human").Body!;
        body["username"]!.GetValue<string>().Should().Be("anna@acme.it");
        body["email"]!["email"]!.GetValue<string>().Should().Be("anna@acme.it");
        body["email"]!["isVerified"]!.GetValue<bool>().Should().BeTrue();
        body["password"]!["changeRequired"]!.GetValue<bool>().Should().BeFalse();
        body["profile"]!["givenName"]!.GetValue<string>().Should().Be("Anna");
    }

    [Fact]
    public async Task AnAccountThatExists_IsNeverTouched()
    {
        var zitadel = Zitadel().Answers(Search, """{"result":[{"userId":"u9"}]}""");

        (await Service(zitadel, Valid).AcceptAsync(Accept())).Error!.Code.Should().Be(ProblemCode.InvitationAccountExists);

        zitadel.Paths.Should().Equal(ReadAuthRequest, Search);
    }

    [Fact]
    public async Task ARefusedPassword_SaysWhichRule()
    {
        var zitadel = Zitadel().Refuses(Create, "COMMA-x");

        var error = (await Service(zitadel, Valid).AcceptAsync(Accept("no digits here"))).Error!;

        error.Code.Should().Be(ProblemCode.PasswordRejected);
        error.Args.Should().Contain("reason", "number");
    }

    // An account made for a sign-in that cannot end would surprise its owner next time.
    [Fact]
    public async Task ADeadSignIn_CreatesNothing()
    {
        var zitadel = Zitadel().Refuses(ReadAuthRequest, "X", HttpStatusCode.NotFound);

        (await Service(zitadel, Valid).AcceptAsync(Accept())).Error!.Code.Should().Be(ProblemCode.SignInExpired);

        zitadel.Paths.Should().NotContain(Create);
    }

    [Fact]
    public void ATokenIsLongAndFitsAnAddress()
    {
        var token = InviteToken.Create();
        token.Should().MatchRegex("^[A-Za-z0-9_-]{43}$").And.NotBe(InviteToken.Create());
        InviteToken.Hash(token).Should().HaveLength(64);
    }
}
