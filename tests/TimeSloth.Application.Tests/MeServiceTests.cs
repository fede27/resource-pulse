using Microsoft.EntityFrameworkCore;
using TimeSloth.Common.Auth;
using TimeSloth.Common.Tenancy;
using TimeSloth.Domain.Access;
using TimeSloth.Domain.Resources;
using TimeSloth.Domain.Roles;
using TimeSloth.Domain.Tenancy;
using TimeSloth.Persistence;
using TimeSloth.Persistence.ControlPlane;
using TimeSloth.Services.Access;
using TimeSloth.Services.Identity;

namespace TimeSloth.Application.Tests;

// GET /api/me (gap #8 / ADR-0024): the caller's identity + linked resource + job
// role, plus the application role held in this tenant (ADR-0030).
public class MeServiceTests
{
    private sealed class StubCurrentUser(bool authenticated, CurrentUser user, string? scheme = "FakeAuth")
        : ICurrentUserAccessor
    {
        public bool IsAuthenticated { get; } = authenticated;
        public CurrentUser User { get; } = user;
        public string? AuthenticationScheme { get; } = authenticated ? scheme : null;
    }

    private sealed class StubAccess(AppRole? role) : ICurrentAccess
    {
        public AppRole? Role { get; } = role;
        public bool IsMember => Role is not null;
        public bool Has(AppRole required) => Role is { } r && r >= required;
    }

    private sealed class StubProfiles(VerifiedProfile? profile) : IVerifiedProfileSource
    {
        public Task<VerifiedProfile?> GetAsync(CancellationToken ct = default) => Task.FromResult(profile);
    }

    private static readonly IVerifiedProfileSource NoProfile = new StubProfiles(null);

    private static CurrentUser User(string sub, string name = "Claim Name", string email = "u@x") =>
        new(sub, email, name, new Dictionary<string, string>());

    private static TimeSlothDbContext NewDb() =>
        new(new DbContextOptionsBuilder<TimeSlothDbContext>()
            .UseInMemoryDatabase($"me-{Guid.NewGuid()}")
            .Options);

    private static ControlPlaneDbContext NewControlPlane(params Tenant[] tenants)
    {
        var controlPlane = new ControlPlaneDbContext(new DbContextOptionsBuilder<ControlPlaneDbContext>()
            .UseInMemoryDatabase($"me-cp-{Guid.NewGuid()}")
            .Options);
        controlPlane.Tenants.AddRange(tenants);
        controlPlane.SaveChanges();
        return controlPlane;
    }

    // Reads TenantScope: unresolved unless a test opens one.
    private static readonly ITenantContext NoTenant = new AmbientTenantContext();

    // The registry holds every tenant and has no RLS: the name must be the caller's.
    [Theory]
    [InlineData(AppRole.Viewer, "Acme s.r.l.")]
    [InlineData(null, null)]
    public async Task TenantName_IsTheCallersOwn_AndOnlyForAMember(AppRole? role, string? expected)
    {
        var other = Tenant.Create("other", "Other S.p.A.");
        var acme = Tenant.Create("acme", "Acme s.r.l.");
        using var scope = TenantScope.For(acme.Id);
        var svc = new MeService(
            new StubCurrentUser(true, User("sub-x")),
            new StubAccess(role),
            NoProfile,
            NewDb(),
            NewControlPlane(other, acme),
            new AmbientTenantContext());

        var me = (await svc.GetAsync()).Value;

        me.TenantName.Should().Be(expected);
    }

    [Fact]
    public async Task LinkedResourceWithRole_ResolvesResourceRoleAndName()
    {
        var db = NewDb();
        var role = Role.Create("Team Lead");
        var res = Resource.Create("Tizio", Guid.NewGuid());
        res.AssignToRole(role.Id);
        var membership = Membership.Invite("tizio@x.com", AppRole.Planner);
        membership.ClaimBy("sub-123");
        membership.LinkToResource(res.Id);
        db.Memberships.Add(membership);
        db.Roles.Add(role);
        db.Resources.Add(res);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var svc = new MeService(
            new StubCurrentUser(true, User("sub-123", name: "Ignored Claim")),
            new StubAccess(AppRole.Planner),
            NoProfile,
            db,
            NewControlPlane(),
            NoTenant);
        var me = (await svc.GetAsync()).Value;

        me.IsAuthenticated.Should().BeTrue();
        me.Sub.Should().Be("sub-123");
        me.ResourceId.Should().Be(res.Id);
        me.RoleId.Should().Be(role.Id);
        me.RoleName.Should().Be("Team Lead");
        me.Name.Should().Be("Tizio"); // resource name wins over claim name
    }

    [Fact]
    public async Task NoLinkedResource_FallsBackToClaimName_NullResource()
    {
        var db = NewDb();
        var svc = new MeService(
            new StubCurrentUser(true, User("unknown-sub", name: "Dev User")),
            new StubAccess(AppRole.Viewer),
            NoProfile,
            db,
            NewControlPlane(),
            NoTenant);

        var me = (await svc.GetAsync()).Value;

        me.IsAuthenticated.Should().BeTrue();
        me.ResourceId.Should().BeNull();
        me.RoleId.Should().BeNull();
        me.RoleName.Should().BeNull();
        me.Name.Should().Be("Dev User");
    }

    [Theory]
    [InlineData(AppRole.Viewer)]
    [InlineData(AppRole.Planner)]
    [InlineData(AppRole.Owner)]
    public async Task AccessRole_ComesFromTheMembershipStore(AppRole role)
    {
        var db = NewDb();
        var svc = new MeService(new StubCurrentUser(true, User("sub-x")), new StubAccess(role), NoProfile, db, NewControlPlane(), NoTenant);

        var me = (await svc.GetAsync()).Value;

        me.IsMember.Should().BeTrue();
        me.AccessRole.Should().Be(role);
    }

    // The endpoint is deliberately exempt from the membership requirement: it must
    // answer for a non-member so the client can render "you have no access" rather
    // than a blank screen (ADR-0030).
    [Fact]
    public async Task AuthenticatedNonMember_IsAuthenticatedButNotAMember()
    {
        var db = NewDb();
        var svc = new MeService(new StubCurrentUser(true, User("stranger")), new StubAccess(null), NoProfile, db, NewControlPlane(), NoTenant);

        var me = (await svc.GetAsync()).Value;

        me.IsAuthenticated.Should().BeTrue();
        me.IsMember.Should().BeFalse();
        me.AccessRole.Should().BeNull();
    }

    [Fact]
    public async Task Unauthenticated_ReturnsNotAuthenticated()
    {
        var db = NewDb();
        var svc = new MeService(
            new StubCurrentUser(false, CurrentUser.Anonymous),
            new StubAccess(null),
            NoProfile,
            db,
            NewControlPlane(),
            NoTenant);

        var me = (await svc.GetAsync()).Value;

        me.IsAuthenticated.Should().BeFalse();
        me.ResourceId.Should().BeNull();
        me.IsMember.Should().BeFalse();
    }

    // Zitadel's access token carries neither email nor name: /api/me shows the
    // verified profile's, because that address is the one an invite must use.
    [Fact]
    public async Task EmailAndName_ComeFromTheVerifiedProfile_WhenTheTokenHasNone()
    {
        var db = NewDb();
        var svc = new MeService(
            new StubCurrentUser(true, User("zitadel-sub", name: "", email: "")),
            new StubAccess(null),
            new StubProfiles(new VerifiedProfile("anna@x.com", "Anna Blu")),
            db,
            NewControlPlane(),
            NoTenant);

        var me = (await svc.GetAsync()).Value;

        me.Email.Should().Be("anna@x.com");
        me.Name.Should().Be("Anna Blu");
    }

    // An address the provider does not vouch for could not claim an invite, so it
    // is not shown as the one to be invited with.
    [Fact]
    public async Task NoVerifiedProfile_ShowsNoEmail_EvenIfTheTokenCarriesOne()
    {
        var db = NewDb();
        var svc = new MeService(
            new StubCurrentUser(true, User("sub-y", email: "claimed@x.com")),
            new StubAccess(null),
            NoProfile,
            db,
            NewControlPlane(),
            NoTenant);

        var me = (await svc.GetAsync()).Value;

        me.Email.Should().BeEmpty();
    }
}
