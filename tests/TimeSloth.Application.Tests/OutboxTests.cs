using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using TimeSloth.Common.Tenancy;
using TimeSloth.Domain.Access;
using TimeSloth.Domain.Tenancy;
using TimeSloth.Mail;
using TimeSloth.Persistence;
using TimeSloth.Persistence.ControlPlane;
using TimeSloth.Persistence.Outbox;
using TimeSloth.Services.Access;
using TimeSloth.Services.Outbox;

namespace TimeSloth.Application.Tests;

// From an invite to its mail (ADR-0041): the event is saved with the change, and
// whoever sends it may fail, come late, or find that there is nobody left to tell.
public sealed class OutboxTests : IDisposable
{
    private sealed class Clock : TimeProvider
    {
        // Ahead of the machine's: the events carry the real time.
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow.AddMinutes(1);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Sender : IMailSender
    {
        public bool Broken { get; set; }
        public int Attempts { get; private set; }
        public List<OutgoingMail> Sent { get; } = [];

        public Func<Task>? WhileSending { get; set; }

        public async Task SendAsync(OutgoingMail mail, CancellationToken ct = default)
        {
            Attempts++;
            if (Broken) throw new InvalidOperationException("550 no");
            if (WhileSending is { } act) await act();
            Sent.Add(mail);
        }
    }

    private readonly string _name = $"outbox-{Guid.NewGuid()}";
    private readonly Clock _clock = new();
    private readonly Sender _sender = new();
    private readonly Tenant _tenant = Tenant.Create("acme", "Acme S.p.A.");
    private readonly IDisposable _scope;

    public OutboxTests()
    {
        using var control = ControlPlane();
        control.Tenants.Add(_tenant);
        control.SaveChanges();
        _scope = TenantScope.For(_tenant.Id);
    }

    public void Dispose() => _scope.Dispose();

    private ControlPlaneDbContext ControlPlane() =>
        new(new DbContextOptionsBuilder<ControlPlaneDbContext>().UseInMemoryDatabase(_name + "-cp").Options);

    private TimeSlothDbContext Db() =>
        new(new DbContextOptionsBuilder<TimeSlothDbContext>()
            .UseInMemoryDatabase(_name)
            .AddInterceptors(new OutboxInterceptor())
            .Options);

    private async Task ProcessAsync()
    {
        await using var db = Db();
        await using var control = ControlPlane();
        var handler = new InvitationMailHandler(db, control, new AmbientTenantContext(), new MailTemplates(), _sender,
            new InvitationMailOptions(new Uri("https://app.example.com"), "it"), _clock);
        await new OutboxProcessor(db, [handler], _clock, NullLogger<OutboxProcessor>.Instance).ProcessDueAsync();
    }

    private async Task<Guid> InviteAsync()
    {
        await using var db = Db();
        var m = Membership.Invite("anna@acme.it", AppRole.Planner);
        db.Memberships.Add(m);
        await db.SaveChangesAsync();
        return m.Id;
    }

    private async Task<OutboxMessage> MessageAsync()
    {
        await using var db = Db();
        return await db.OutboxMessages.SingleAsync();
    }

    [Fact]
    public async Task AnInvite_IsMailedOnce()
    {
        await InviteAsync();
        await ProcessAsync();
        await ProcessAsync();

        var mail = _sender.Sent.Should().ContainSingle().Subject;
        mail.To.Should().Be("anna@acme.it");
        mail.Subject.Should().Contain("Acme S.p.A.");
        mail.Text.Should().Contain("consultare e modificare").And.Contain("https://app.example.com/login/invite#");
        (await MessageAsync()).Status.Should().Be(OutboxStatus.Processed);
    }

    private string LastToken() =>
        System.Text.RegularExpressions.Regex.Match(_sender.Sent[^1].Text, @"login/invite#(\S+)").Groups[1].Value;

    private async Task<Membership> InvitedAsync()
    {
        await using var db = Db();
        return await db.Memberships.SingleAsync();
    }

    [Fact]
    public async Task OnlyTheHashOfTheLinkIsKept_AndItLastsAWeek()
    {
        await InviteAsync();
        await ProcessAsync();

        var m = await InvitedAsync();
        m.InviteTokenHash.Should().Be(InviteToken.Hash(LastToken())).And.NotBe(LastToken());
        m.InviteTokenExpiresAt.Should().Be(_clock.Now.UtcDateTime.AddDays(7));
    }

    // Two requests waiting together: only the later leaves, or its link would be killed.
    [Fact]
    public async Task AskedAgainBeforeItLeft_OneMailLeaves()
    {
        await InviteAsync();
        await using (var db = Db())
        {
            (await db.Memberships.SingleAsync()).ResendInvite();
            await db.SaveChangesAsync();
        }

        await ProcessAsync();

        _sender.Sent.Should().ContainSingle();
        (await InvitedAsync()).InviteTokenHash.Should().Be(InviteToken.Hash(LastToken()));
    }

    [Fact]
    public async Task ASecondMail_ReplacesTheLink_AndOneThatFailsDoesNot()
    {
        await InviteAsync();
        await ProcessAsync();
        var first = LastToken();

        await using (var db = Db())
        {
            (await db.Memberships.SingleAsync()).ResendInvite();
            await db.SaveChangesAsync();
        }
        _sender.Broken = true;
        await ProcessAsync();
        (await InvitedAsync()).InviteTokenHash.Should().Be(InviteToken.Hash(first));

        _sender.Broken = false;
        _clock.Now = _clock.Now.AddMinutes(2);
        await ProcessAsync();
        LastToken().Should().NotBe(first);
        (await InvitedAsync()).InviteTokenHash.Should().Be(InviteToken.Hash(LastToken()));
    }

    // The mail was leaving for the old address while the Owner corrected it: that link
    // must not become a way in for the new one.
    [Fact]
    public async Task AnAddressCorrectedWhileTheMailLeaves_LeavesNoValidLink()
    {
        await InviteAsync();
        _sender.WhileSending = async () =>
        {
            _sender.WhileSending = null;
            await using var db = Db();
            (await db.Memberships.SingleAsync()).ChangeEmail("other@acme.it");
            await db.SaveChangesAsync();
        };

        await ProcessAsync();

        _sender.Sent.Should().ContainSingle(m => m.To == "anna@acme.it");
        (await InvitedAsync()).InviteTokenHash.Should().BeNull();
    }

    [Fact]
    public async Task SavingAgain_DoesNotAnnounceAgain()
    {
        await using var db = Db();
        var m = Membership.Invite("anna@acme.it", AppRole.Planner);
        db.Memberships.Add(m);
        await db.SaveChangesAsync();
        m.ChangeRole(AppRole.Viewer);
        await db.SaveChangesAsync();

        (await db.OutboxMessages.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task AnEventNobodyActsOn_LeavesNoRow()
    {
        await using var db = Db();
        var resource = Domain.Resources.Resource.Create("Anna", Guid.NewGuid());
        resource.AssignToTeam(Guid.NewGuid());
        resource.DomainEvents.Should().NotBeEmpty();
        db.Resources.Add(resource);
        await db.SaveChangesAsync();

        (await db.OutboxMessages.AnyAsync()).Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhoWasRevokedOrIsAlreadyIn_IsNotMailed(bool revoked)
    {
        var id = await InviteAsync();
        await using (var db = Db())
        {
            var m = await db.Memberships.SingleAsync(x => x.Id == id);
            if (revoked) db.Memberships.Remove(m);
            else m.ClaimBy("sub");
            await db.SaveChangesAsync();
        }

        await ProcessAsync();

        _sender.Attempts.Should().Be(0);
        (await MessageAsync()).Status.Should().Be(OutboxStatus.Skipped);
    }

    [Fact]
    public async Task AFailedMail_WaitsItsTurn_ThenLeaves()
    {
        await InviteAsync();
        _sender.Broken = true;
        await ProcessAsync();
        await ProcessAsync();
        _sender.Attempts.Should().Be(1, "the second pass comes before the wait is over");
        (await MessageAsync()).LastError.Should().Be("550 no");

        _sender.Broken = false;
        _clock.Now = _clock.Now.AddMinutes(2);
        await ProcessAsync();

        _sender.Sent.Should().ContainSingle();
        (await MessageAsync()).LastError.Should().BeNull();
    }

    [Fact]
    public async Task AMailThatNeverLeaves_StopsBeingTried()
    {
        await InviteAsync();
        _sender.Broken = true;
        for (var i = 0; i < 10; i++)
        {
            await ProcessAsync();
            _clock.Now = _clock.Now.AddDays(1);
        }

        _sender.Attempts.Should().Be(6);
        (await MessageAsync()).Status.Should().Be(OutboxStatus.Failed);
    }

    // Two workers overlap while a deploy rolls over.
    [Fact]
    public async Task ARowAnotherProcessTook_IsLeftAlone()
    {
        await InviteAsync();
        await using var mine = Db();
        await using var theirs = Db();
        var now = _clock.Now.UtcDateTime;

        (await theirs.OutboxMessages.SingleAsync()).Start(now);
        var stale = await mine.OutboxMessages.SingleAsync();
        await theirs.SaveChangesAsync();
        stale.Start(now);
        await FluentActions.Awaiting(() => mine.SaveChangesAsync()).Should().ThrowAsync<DbUpdateConcurrencyException>();

        await ProcessAsync();
        _sender.Attempts.Should().Be(0, "the other process holds the lease");
    }

    [Theory]
    [InlineData("smtp.example.com", true, "s", "p", false)]
    [InlineData("localhost", true, null, null, true)]
    [InlineData("smtp.example.com", false, "s", null, false)]
    [InlineData("smtp.example.com", false, "s", "p", true)]
    public void HalfConfiguredMail_StopsTheProcess(string host, bool plaintext, string? user, string? password, bool valid)
    {
        var act = new SmtpSettings { Host = host, AllowPlaintext = plaintext, User = user, Password = password, From = "noreply@example.com" }
            .Invoking(s => s.Validate());
        if (valid) act.Should().NotThrow();
        else act.Should().Throw<InvalidOperationException>();
    }
}
