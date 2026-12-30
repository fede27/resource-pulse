using Microsoft.EntityFrameworkCore;
using TimeSloth.Common.Auth;
using TimeSloth.Common.Results;
using TimeSloth.Domain.Access;
using TimeSloth.Common.Tenancy;
using TimeSloth.Domain.Resources;
using TimeSloth.Domain.Tenancy;
using TimeSloth.Persistence;
using TimeSloth.Persistence.ControlPlane;
using TimeSloth.Persistence.Outbox;
using TimeSloth.Services.Access;

namespace TimeSloth.Application.Tests;

// Administering who may act in the tenant (ADR-0030). The two guards under test
// are both statements the aggregate cannot make on its own: one is about the SET
// of memberships, the other about the CALLER.
public sealed class MembershipAdministrationTests : IDisposable
{
    private const string CallerSub = "owner-sub";

    private sealed class StubCurrentUser(string sub) : ICurrentUserAccessor
    {
        public bool IsAuthenticated => true;
        public CurrentUser User { get; } = new(sub, "owner@x.com", "Owner", new Dictionary<string, string>());
        public string? AuthenticationScheme => "TestScheme";
    }

    private static TimeSlothDbContext NewDb() =>
        new(new DbContextOptionsBuilder<TimeSlothDbContext>()
            .UseInMemoryDatabase($"memberships-{Guid.NewGuid()}")
            .AddInterceptors(new OutboxInterceptor())
            .Options);

    private static readonly Tenant Acme = Tenant.Create("acme", "Acme S.p.A.");
    private readonly IDisposable _scope = TenantScope.For(Acme.Id);

    public void Dispose() => _scope.Dispose();

    private static ControlPlaneDbContext Registry()
    {
        var control = new ControlPlaneDbContext(new DbContextOptionsBuilder<ControlPlaneDbContext>()
            .UseInMemoryDatabase($"memberships-cp-{Guid.NewGuid()}").Options);
        control.Tenants.Add(Acme);
        control.SaveChanges();
        return control;
    }

    private static MembershipService ServiceFor(TimeSlothDbContext db, string callerSub = CallerSub) =>
        new(db, Registry(), new AmbientTenantContext(), new StubCurrentUser(callerSub), TimeProvider.System);

    private static async Task<(TimeSlothDbContext Db, Membership Caller)> WithOwnerAsync(
        params (string Email, AppRole Role, string? Sub)[] others)
    {
        var db = NewDb();

        var caller = Membership.Invite("owner@x.com", AppRole.Owner);
        caller.ClaimBy(CallerSub, "Owner");
        db.Memberships.Add(caller);

        foreach (var (email, role, sub) in others)
        {
            var m = Membership.Invite(email, role);
            if (sub is not null) m.ClaimBy(sub);
            db.Memberships.Add(m);
        }

        await db.SaveChangesAsync();
        return (db, caller);
    }

    [Fact]
    public async Task Invite_CreatesAPendingGrant()
    {
        var (db, _) = await WithOwnerAsync();

        var result = await ServiceFor(db).InviteAsync(
            new InviteMembershipDto { Email = "anna@x.com", Role = AppRole.Planner });

        result.IsSuccess.Should().BeTrue();
        result.Value.IsPending.Should().BeTrue();
        result.Value.Role.Should().Be(AppRole.Planner);
    }

    // Locking yourself out is never what you meant, and another owner can do it.
    [Fact]
    public async Task ChangingYourOwnRole_IsRefused()
    {
        var (db, caller) = await WithOwnerAsync(("second@x.com", AppRole.Owner, "sub-2"));

        var result = await ServiceFor(db).UpdateAsync(
            caller.Id, new UpdateMembershipDto { Role = AppRole.Viewer });

        result.Error!.Kind.Should().Be(ServiceErrorKind.Conflict);
    }

    [Fact]
    public async Task RevokingYourOwnMembership_IsRefused()
    {
        var (db, caller) = await WithOwnerAsync(("second@x.com", AppRole.Owner, "sub-2"));

        var result = await ServiceFor(db).RevokeAsync(caller.Id);

        result.Error!.Kind.Should().Be(ServiceErrorKind.Conflict);
    }

    // Demoting the last owner leaves a tenant nobody can ever administer again —
    // including to undo the demotion.
    [Fact]
    public async Task DemotingTheLastOwner_IsRefused()
    {
        var (db, _) = await WithOwnerAsync(("other@x.com", AppRole.Planner, "sub-2"));
        var lastOwner = await db.Memberships.SingleAsync(m => m.Role == AppRole.Owner);

        // Act as somebody else, so the self-guard is not what refuses this.
        var result = await ServiceFor(db, "sub-2").UpdateAsync(
            lastOwner.Id, new UpdateMembershipDto { Role = AppRole.Planner });

        result.Error!.Kind.Should().Be(ServiceErrorKind.Conflict);
        result.Error!.Message.Should().Contain("last owner");
    }

    [Fact]
    public async Task RevokingTheLastOwner_IsRefused()
    {
        var (db, _) = await WithOwnerAsync(("other@x.com", AppRole.Planner, "sub-2"));
        var lastOwner = await db.Memberships.SingleAsync(m => m.Role == AppRole.Owner);

        var result = await ServiceFor(db, "sub-2").RevokeAsync(lastOwner.Id);

        result.Error!.Kind.Should().Be(ServiceErrorKind.Conflict);
    }

    [Fact]
    public async Task DemotingAnOwner_IsAllowedWhileAnotherRemains()
    {
        var (db, _) = await WithOwnerAsync(("second@x.com", AppRole.Owner, "sub-2"));
        var second = await db.Memberships.SingleAsync(m => m.UserSub == "sub-2");

        var result = await ServiceFor(db).UpdateAsync(
            second.Id, new UpdateMembershipDto { Role = AppRole.Viewer });

        result.IsSuccess.Should().BeTrue();
        result.Value.Role.Should().Be(AppRole.Viewer);
    }

    // A pending owner invite counts towards the owner tally: it is a grant somebody
    // made, and re-inviting is always available if it goes unclaimed.
    [Fact]
    public async Task APendingOwnerInvite_CountsAsAnOwner()
    {
        var (db, _) = await WithOwnerAsync(("pending@x.com", AppRole.Owner, null));
        var claimedOwner = await db.Memberships.SingleAsync(m => m.UserSub == CallerSub);

        var result = await ServiceFor(db, "other-sub").UpdateAsync(
            claimedOwner.Id, new UpdateMembershipDto { Role = AppRole.Viewer });

        result.IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task GetAll_FlagsTheCallersOwnRow()
    {
        var (db, _) = await WithOwnerAsync(("anna@x.com", AppRole.Viewer, "sub-2"));

        var rows = (await ServiceFor(db).GetAllAsync()).Value.Members;

        rows.Should().HaveCount(2);
        rows.Single(r => r.Email == "owner@x.com").IsSelf.Should().BeTrue();
        rows.Single(r => r.Email == "anna@x.com").IsSelf.Should().BeFalse();
    }

    // ── Seats (ADR-0042) ─────────────────────────────────────────────────────

    // Five by default: the owner, one member and three invites fill it.
    private static Task<(TimeSlothDbContext Db, Membership Caller)> FullAsync() => WithOwnerAsync(
        ("a@x.com", AppRole.Planner, "sub-a"), ("b@x.com", AppRole.Viewer, null),
        ("c@x.com", AppRole.Viewer, null), ("d@x.com", AppRole.Viewer, null));

    [Fact]
    public async Task APendingInviteTakesASeat_AndAFullTenantInvitesNobody()
    {
        var (db, _) = await FullAsync();

        var result = await ServiceFor(db).InviteAsync(new InviteMembershipDto { Email = "e@x.com" });

        result.Error!.Code.Should().Be(ProblemCode.SeatLimitReached);
        result.Error.Args.Should().Contain("used", 5).And.Contain("max", 5);
        (await ServiceFor(db).GetAllAsync()).Value.MaxMembers.Should().Be(5);
    }

    [Fact]
    public async Task RevokingAnInvite_FreesItsSeat()
    {
        var (db, _) = await FullAsync();
        var invite = await db.Memberships.SingleAsync(m => m.Email == "b@x.com");

        (await ServiceFor(db).RevokeAsync(invite.Id)).IsSuccess.Should().BeTrue();

        (await ServiceFor(db).InviteAsync(new InviteMembershipDto { Email = "e@x.com" })).IsSuccess.Should().BeTrue();
    }

    // Before the seats: "they are already here" is the useful answer in a full tenant.
    [Theory]
    [InlineData("A@X.com ", false)]
    [InlineData("b@x.com", true)]
    public async Task AnAddressAlreadyHere_IsNamed(string address, bool pending)
    {
        var (db, _) = await FullAsync();

        var error = (await ServiceFor(db).InviteAsync(new InviteMembershipDto { Email = address })).Error!;

        error.Code.Should().Be(ProblemCode.MembershipExists);
        error.Args.Should().Contain("pending", pending);
        error.Args!["membershipId"].Should().BeOfType<Guid>().And.NotBe(Guid.Empty);
    }

    // ── The linked person ────────────────────────────────────────────────────

    private static async Task<Guid> PersonAsync(TimeSlothDbContext db, string name)
    {
        var person = Resource.Create(name, Guid.NewGuid());
        db.Resources.Add(person);
        await db.SaveChangesAsync();
        return person.Id;
    }

    [Fact]
    public async Task APersonIsLinkedWithTheInvite_AndToOneMemberOnly()
    {
        var (db, _) = await WithOwnerAsync();
        var anna = await PersonAsync(db, "Anna");

        var invited = (await ServiceFor(db).InviteAsync(new InviteMembershipDto { Email = "anna@x.com", ResourceId = anna })).Value;
        invited.ResourceName.Should().Be("Anna");

        var second = await ServiceFor(db).InviteAsync(new InviteMembershipDto { Email = "other@x.com", ResourceId = anna });
        second.Error!.Code.Should().Be(ProblemCode.PersonAlreadyLinked);
        second.Error.Args.Should().Contain("person", "Anna");

        (await ServiceFor(db).UpdateAsync(invited.Id, new UpdateMembershipDto { Role = invited.Role })).Value
            .ResourceId.Should().BeNull();
    }

    [Fact]
    public async Task APersonWhoIsNotHere_CannotBeLinked()
    {
        var (db, caller) = await WithOwnerAsync();

        (await ServiceFor(db).UpdateAsync(caller.Id, new UpdateMembershipDto { Role = AppRole.Owner, ResourceId = Guid.NewGuid() }))
            .Error!.Kind.Should().Be(ServiceErrorKind.NotFound);
    }

    // Or the only owner of a tenant could never have "my projects".
    [Fact]
    public async Task AnOwner_MayLinkTheirOwnPerson()
    {
        var (db, caller) = await WithOwnerAsync();
        var person = await PersonAsync(db, "Olga");

        (await ServiceFor(db).UpdateAsync(caller.Id, new UpdateMembershipDto { Role = AppRole.Owner, ResourceId = person }))
            .Value.ResourceId.Should().Be(person);
    }

    // ── The mail ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task ANewInvite_SaysItsMailIsWaiting()
    {
        var (db, _) = await WithOwnerAsync();

        (await ServiceFor(db).InviteAsync(new InviteMembershipDto { Email = "anna@x.com" })).Value
            .InvitationMail.Should().Be(InvitationMailState.Queued);
    }

    [Fact]
    public async Task TheMailStateIsTheOneOfTheLatestMail()
    {
        var (db, _) = await WithOwnerAsync(("anna@x.com", AppRole.Viewer, null));
        var invite = await db.Memberships.SingleAsync(m => m.Email == "anna@x.com");
        var message = (await db.OutboxMessages.ToListAsync()).Single(m => m.Payload.Contains(invite.Id.ToString()));

        async Task<InvitationMailState?> StateAsync() =>
            (await ServiceFor(db).GetAllAsync()).Value.Members.Single(m => m.Id == invite.Id).InvitationMail;

        message.Start(DateTime.UtcNow);
        message.Fail(DateTime.UtcNow, "550 no");
        await db.SaveChangesAsync();
        (await StateAsync()).Should().Be(InvitationMailState.Retrying);

        (await ServiceFor(db).ResendInviteAsync(invite.Id)).Value.InvitationMail.Should().Be(InvitationMailState.Queued);
    }

    [Fact]
    public async Task WhoHasSignedIn_CanBeNeitherMailedNorCorrected()
    {
        var (db, _) = await WithOwnerAsync(("anna@x.com", AppRole.Viewer, "sub-2"));
        var member = await db.Memberships.SingleAsync(m => m.UserSub == "sub-2");

        (await ServiceFor(db).ResendInviteAsync(member.Id)).Error!.Code.Should().Be(ProblemCode.InviteAlreadyAccepted);
        (await ServiceFor(db).CorrectAddressAsync(member.Id, new CorrectInviteAddressDto { Email = "z@x.com" }))
            .Error!.Code.Should().Be(ProblemCode.InviteAlreadyAccepted);
    }

    [Fact]
    public async Task CorrectingTheAddress_KillsTheLinkAndMailsAgain()
    {
        var (db, _) = await WithOwnerAsync(("ana@x.com", AppRole.Viewer, null));
        var invite = await db.Memberships.SingleAsync(m => m.Email == "ana@x.com");
        invite.IssueInviteToken("hash", DateTime.UtcNow.AddDays(7));
        await db.SaveChangesAsync();
        var before = await db.OutboxMessages.CountAsync();

        (await ServiceFor(db).CorrectAddressAsync(invite.Id, new CorrectInviteAddressDto { Email = "anna@x.com" }))
            .Value.Email.Should().Be("anna@x.com");

        (await db.Memberships.SingleAsync(m => m.Id == invite.Id)).InviteTokenHash.Should().BeNull();
        (await db.OutboxMessages.CountAsync()).Should().Be(before + 1);
        (await ServiceFor(db).CorrectAddressAsync(invite.Id, new CorrectInviteAddressDto { Email = "owner@x.com" }))
            .Error!.Code.Should().Be(ProblemCode.MembershipExists);
    }

    // One seat is enough to mail the world, one corrected address at a time.
    [Fact]
    public async Task InvitationMailsHaveADailyLimit()
    {
        var (db, _) = await WithOwnerAsync(("anna@x.com", AppRole.Viewer, null));
        var id = (await db.Memberships.SingleAsync(m => m.Email == "anna@x.com")).Id;

        ServiceResult<MembershipReadDto> last = default;
        for (var i = 0; i < 60 && (i == 0 || last.IsSuccess); i++)
            last = await ServiceFor(db).CorrectAddressAsync(id, new CorrectInviteAddressDto { Email = $"anna{i}@x.com" });

        last.Error!.Code.Should().Be(ProblemCode.InvitationMailLimitReached);
        (await db.OutboxMessages.CountAsync()).Should().Be(50);
    }
}
