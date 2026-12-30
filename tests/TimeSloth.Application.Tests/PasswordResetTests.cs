using System.Net;
using Microsoft.AspNetCore.Mvc;
using TimeSloth.Common.Results;
using TimeSloth.Http.Auth;
using TimeSloth.Services.Identity.Login;

namespace TimeSloth.Application.Tests;

// The self-service password reset (ADR-0031, amended). What matters: an anonymous
// caller learns nothing about who has an account, and the holder of a valid link
// is told precisely why a password was refused.
public class PasswordResetTests
{
    private const string Search = "POST /v2/users";
    private const string Methods = "GET /v2/users/u1/authentication_methods";
    private const string Send = "POST /v2/users/u1/password_reset";
    private const string SetPassword = "POST /v2/users/u1/password";

    private const string OneUser = """{"details":{"totalResult":"1"},"result":[{"userId":"u1"}]}""";
    private const string HasPassword = """{"authMethodTypes":["AUTHENTICATION_METHOD_TYPE_PASSWORD"]}""";

    private static ZitadelStub WithUser() =>
        new ZitadelStub().Answers(Search, OneUser).Answers(Methods, HasPassword).Answers(Send, "{}");

    [Fact]
    public async Task MailsALinkToOurOwnPage()
    {
        var zitadel = WithUser();

        await zitadel.Service().SendPasswordResetAsync("anna");

        var link = zitadel.Calls.Single(c => c.Path == "/v2/users/u1/password_reset").Body!["sendLink"]!;
        link["notificationType"]!.GetValue<string>().Should().Be("NOTIFICATION_TYPE_Email");
        link["urlTemplate"]!.GetValue<string>()
            .Should().Be("https://app.example.test/login/reset?userId={{.UserID}}&code={{.Code}}");
    }

    // Zitadel itself would mail this user, and the link would give a Google account
    // a password nobody asked for.
    [Theory]
    [InlineData("""{"details":{}}""")]
    [InlineData("""{"authMethodTypes":["AUTHENTICATION_METHOD_TYPE_IDP"]}""")]
    public async Task DoesNotMailAUserWithoutAPassword(string methods)
    {
        var zitadel = WithUser().Answers(Methods, methods);

        await zitadel.Service().SendPasswordResetAsync("anna");

        zitadel.Paths.Should().NotContain(Send);
    }

    [Fact]
    public async Task DoesNotMailWhenTheAuthenticationMethodsCannotBeRead()
    {
        var zitadel = WithUser().Refuses(Methods, "X", HttpStatusCode.Forbidden);

        await zitadel.Service().SendPasswordResetAsync("anna");

        zitadel.Paths.Should().NotContain(Send);
    }

    [Theory]
    [InlineData("""{"details":{}}""")]
    [InlineData("""{"result":[{"userId":"u1"},{"userId":"u2"}]}""")]
    public async Task DoesNotMailWhenTheNameIsUnknownOrAmbiguous(string result)
    {
        var zitadel = WithUser().Answers(Search, result);

        await zitadel.Service().SendPasswordResetAsync("anna");

        zitadel.Paths.Should().Equal(Search);
    }

    [Fact]
    public async Task MailsOneAccountOnceWithinTheCooldown()
    {
        var clock = new ManualClock();
        var queue = new PasswordResetQueue(clock);
        var zitadel = WithUser();

        await zitadel.Service(queue).SendPasswordResetAsync("anna");
        await zitadel.Service(queue).SendPasswordResetAsync("anna");
        zitadel.Paths.Count(p => p == Send).Should().Be(1);

        clock.Now += PasswordResetQueue.Cooldown;
        await zitadel.Service(queue).SendPasswordResetAsync("anna");
        zitadel.Paths.Count(p => p == Send).Should().Be(2);
    }

    // The anti-enumeration guarantee, at the endpoint: the answer leaves before the
    // identity provider is asked anything, so neither content nor timing can differ.
    [Fact]
    public async Task TheEndpointAnswersWithoutAskingTheIdentityProvider()
    {
        var zitadel = WithUser();
        var queue = new PasswordResetQueue(TimeProvider.System);
        var controller = new LoginController(zitadel.Service(queue), null!, queue, new LoginPageSettings(), null!, null!);

        controller.ForgotPassword(new ForgotPasswordRequestDto { LoginName = " anna " })
            .Should().BeOfType<AcceptedResult>().Which.Value.Should().BeNull();

        zitadel.Calls.Should().BeEmpty();
        await using var queued = queue.ReadAllAsync(CancellationToken.None).GetAsyncEnumerator();
        (await queued.MoveNextAsync()).Should().BeTrue();
        queued.Current.Should().Be("anna");
    }

    [Fact]
    public async Task SetsThePasswordAgainstTheCode()
    {
        var zitadel = new ZitadelStub().Answers(SetPassword, "{}");

        (await zitadel.Service().ResetPasswordAsync("u1", "ABC123", "New-Pass12!")).IsSuccess.Should().BeTrue();

        var body = zitadel.Calls.Single().Body!;
        body["verificationCode"]!.GetValue<string>().Should().Be("ABC123");
        body["newPassword"]!["password"]!.GetValue<string>().Should().Be("New-Pass12!");
    }

    // Wrong code, spent code, unknown user: Zitadel tells them apart, we must not.
    [Theory]
    [InlineData("CODE-woT0xc")]
    [InlineData("COMMAND-2M9fs")]
    [InlineData("COMMAND-G8dh3")]
    public async Task EveryUnusableLinkIsTheSameRefusal(string errorId)
    {
        var zitadel = new ZitadelStub().Refuses(SetPassword, errorId).Answers(Policy, FullPolicy);

        var error = (await zitadel.Service().ResetPasswordAsync("u1", "X", "New-Pass12!")).Error!;

        error.Code.Should().Be(ProblemCode.PasswordResetLinkInvalid);
        error.Args.Should().BeEmpty();
        error.Message.Should().NotContain(errorId);
    }

    private const string Policy = "GET /v2/settings/password/complexity";
    private const string FullPolicy =
        """{"settings":{"minLength":"8","requiresUppercase":true,"requiresLowercase":true,"requiresNumber":true,"requiresSymbol":true}}""";

    // The rule comes from the published policy. The error id is Zitadel's own
    // business: any release may change it, and nothing here may depend on it.
    [Theory]
    [InlineData("Aa1!", "tooShort")]
    [InlineData("new-pass12!", "uppercase")]
    [InlineData("\u00c8new-pass12!", "uppercase")] // an accented capital does not count
    [InlineData("NEW-PASS12!", "lowercase")]
    [InlineData("New-Password!", "number")]
    [InlineData("NewPass12", "symbol")]
    public async Task ARefusedPasswordNamesTheRule(string password, string reason)
    {
        var zitadel = new ZitadelStub()
            .Refuses(SetPassword, "AN-ID-FROM-THE-FUTURE").Answers(Policy, FullPolicy);

        var error = (await zitadel.Service().ResetPasswordAsync("u1", "X", password)).Error!;

        error.Code.Should().Be(ProblemCode.PasswordRejected);
        error.Args!["reason"].Should().Be(reason);
    }

    // The policy explains a refusal and never makes one: only Zitadel judges.
    [Fact]
    public async Task APasswordZitadelAcceptsIsNeverCheckedHere()
    {
        var zitadel = new ZitadelStub().Answers(SetPassword, "{}").Answers(Policy, FullPolicy);

        (await zitadel.Service().ResetPasswordAsync("u1", "X", "weak")).IsSuccess.Should().BeTrue();
        zitadel.Paths.Should().Equal(SetPassword);
    }

    [Theory]
    [InlineData("weak", "tooShort")]
    [InlineData("New-Pass12!", "other")] // meets every rule we can read
    public async Task TheMandatoryChangeExplainsTheRefusalToo(string password, string reason)
    {
        var zitadel = new ZitadelStub()
            .Refuses(SetPassword, "AN-ID-FROM-THE-FUTURE").Answers(Policy, FullPolicy);
        var session = new PendingLoginSession { SessionId = "s", SessionToken = "t", UserId = "u1" };

        var error = (await zitadel.Service().ChangePasswordAsync("ar", session, password)).Error!;

        error.Code.Should().Be(ProblemCode.PasswordRejected);
        error.Args!["reason"].Should().Be(reason);
    }

    // bcrypt's limit, which Zitadel's policy never mentions: it answers a 500 that
    // names no rule. 34 "é" plus four letters are exactly 72 bytes.
    [Fact]
    public async Task APasswordTooLongToHashIsRefusedBeforeAsking()
    {
        var zitadel = new ZitadelStub().Answers(SetPassword, "{}");

        var tooLong = await zitadel.Service().ResetPasswordAsync("u1", "X", "Aa1!" + new string('é', 35));
        tooLong.Error!.Args!["reason"].Should().Be("tooLong");
        zitadel.Calls.Should().BeEmpty();

        (await zitadel.Service().ResetPasswordAsync("u1", "X", "Aa1!" + new string('é', 34)))
            .IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task ABrokenProviderIsNotTheUsersPassword()
    {
        var zitadel = new ZitadelStub()
            .Refuses(SetPassword, "COMMAND-CahN2", HttpStatusCode.InternalServerError, code: 13);

        var error = (await zitadel.Service().ResetPasswordAsync("u1", "X", "New-Pass12!")).Error!;

        error.Kind.Should().Be(ServiceErrorKind.Failure);
        error.Code.Should().BeNull();
    }

    // Our own credential refused: telling the user their link expired would send
    // them round the mail loop for nothing.
    [Fact]
    public async Task ARefusedLoginClientIsNotAnInvalidLink()
    {
        var zitadel = new ZitadelStub().Refuses(SetPassword, "AUTH-x", HttpStatusCode.Unauthorized);

        var error = (await zitadel.Service().ResetPasswordAsync("u1", "X", "New-Pass12!")).Error!;

        error.Kind.Should().Be(ServiceErrorKind.Failure);
        error.Code.Should().BeNull();
    }

    [Fact]
    public async Task ReadsThePolicyWithOmittedFalses()
    {
        var zitadel = new ZitadelStub().Answers("GET /v2/settings/password/complexity",
            """{"settings":{"minLength":"10","requiresUppercase":true,"requiresNumber":true}}""");

        (await zitadel.Service().GetPasswordPolicyAsync()).Value.Should().Be(new PasswordPolicyDto
        {
            MinLength = 10,
            RequiresUppercase = true,
            RequiresLowercase = false,
            RequiresNumber = true,
            RequiresSymbol = false
        });
    }

    [Theory]
    [InlineData("..")]
    [InlineData("a/b")]
    [InlineData("")]
    public void AUserIdThatIsNotAnIdIsRefusedBeforeItBecomesAPath(string userId) =>
        new ResetPasswordRequestDtoValidator()
            .Validate(new ResetPasswordRequestDto { UserId = userId, Code = "X", NewPassword = "p" })
            .IsValid.Should().BeFalse();

    [Theory]
    [InlineData("https://app.example.test/login")]
    [InlineData("app.example.test")]
    [InlineData("ftp://app.example.test")]
    public void AnAppOriginThatIsNotAnOriginStopsTheStart(string origin) =>
        FluentActions.Invoking(() => LoginPageSettings.From(origin)).Should().Throw<InvalidOperationException>();

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
