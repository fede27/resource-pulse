using TimeSloth.Common.Auth;
using TimeSloth.Common.Domain;
using TimeSloth.Common.Tenancy;
using TimeSloth.Domain.Tenancy;
using TimeSloth.Persistence.Tenancy;
using TimeSloth.Services.Access;
using TimeSloth.Services.Tenancy;

namespace TimeSloth.Application.Tests;

// Person -> tenant, through their own membership (ADR-0040).
//
// The point of these tests is the FAIL-CLOSE branches: a resolver that falls back to
// "the first tenant" or "a default tenant" turns a missing grant into a cross-tenant
// data leak, so each way of not belonging is asserted to yield no tenant at all.
//
// MembershipLocator itself is NOT covered here: it is raw SQL under a row-level
// security policy, which EF InMemory has neither of. `TimeSloth.Ops smoke` runs it
// against a real database, in the rehearsal and at every deploy.
public class TenantResolutionTests
{
    private const string Sub = "sub-1";
    private const string Email = "anna@x.com";
    private static readonly Guid TenantId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly MembershipLocation Active = new(TenantId, TenantStatus.Active);

    private sealed class StubCurrentUser(string? sub) : ICurrentUserAccessor
    {
        public bool IsAuthenticated => sub is not null;
        // The token's email is deliberately somebody else's: it must never be used.
        public CurrentUser User { get; } = new(sub ?? "", "token@x.com", "", new Dictionary<string, string>());
        public string? AuthenticationScheme => "TestScheme";
    }

    private sealed class StubProfiles(string? verifiedEmail) : IVerifiedProfileSource
    {
        public int Calls { get; private set; }

        public Task<VerifiedProfile?> GetAsync(CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(verifiedEmail is null ? null : new VerifiedProfile(verifiedEmail, null));
        }
    }

    private sealed class StubLocator : IMembershipLocator
    {
        public Dictionary<string, MembershipLocation> BySubject { get; } = [];
        public Dictionary<string, MembershipLocation> Pending { get; } = [];
        public List<string> Lookups { get; } = [];
        public Action? BeforePendingLookup { get; init; }

        public Task<MembershipLocation?> FindBySubjectAsync(string userSub, CancellationToken ct = default)
        {
            Lookups.Add(userSub);
            return Task.FromResult(BySubject.GetValueOrDefault(userSub));
        }

        public Task<MembershipLocation?> FindPendingInviteAsync(string verifiedEmail, CancellationToken ct = default)
        {
            Lookups.Add(verifiedEmail);
            BeforePendingLookup?.Invoke();
            return Task.FromResult(Pending.GetValueOrDefault(verifiedEmail));
        }

        public Task<InvitationLocation?> FindInvitationAsync(string tokenHash, CancellationToken ct = default) =>
            throw new InvalidOperationException("A link leads to no tenant.");
    }

    private static Task<TenantResolution> ResolveAsync(
        StubLocator locator, string? sub = Sub, IVerifiedProfileSource? profiles = null) =>
        new TenantResolver(new StubCurrentUser(sub), profiles ?? new StubProfiles(Email), locator).ResolveAsync();

    [Fact]
    public async Task ABoundMembership_LeadsToItsTenant_WithoutAskingForTheProfile()
    {
        var locator = new StubLocator { BySubject = { [Sub] = Active } };
        var profiles = new StubProfiles(Email);

        var result = await ResolveAsync(locator, profiles: profiles);

        result.IsResolved.Should().BeTrue();
        result.TenantId.Should().Be(TenantId);
        // A round trip to the identity provider, on every request, for nothing.
        profiles.Calls.Should().Be(0);
    }

    [Fact]
    public async Task APendingInvite_LeadsToTheTenantThatSentIt()
    {
        var result = await ResolveAsync(new StubLocator { Pending = { [Email] = Active } });

        result.TenantId.Should().Be(TenantId);
    }

    // The first page load fires several requests at once: one claims the invite while
    // another is between its two lookups. Neither may be told "you have no access".
    [Fact]
    public async Task AnInviteClaimedMeanwhile_StillLeadsToTheTenant()
    {
        StubLocator locator = null!;
        locator = new StubLocator { BeforePendingLookup = () => locator.BySubject[Sub] = Active };

        (await ResolveAsync(locator)).TenantId.Should().Be(TenantId);
    }

    // ── Fail-close branches ──────────────────────────────────────────────────

    [Fact]
    public async Task AStranger_GetsNoTenant()
    {
        // With exactly one tenant around it is tempting — and catastrophic — to treat
        // it as the default.
        var locator = new StubLocator
        {
            BySubject = { ["somebody-else"] = Active },
            Pending = { ["somebody@x.com"] = Active }
        };

        var result = await ResolveAsync(locator);

        result.Outcome.Should().Be(TenantResolutionOutcome.NoMembership);
        result.TenantId.Should().Be(Guid.Empty);
    }

    // The address in the token is an assertion; only a verified one finds an invite.
    [Fact]
    public async Task AnUnverifiedAddress_FindsNoInvite()
    {
        var locator = new StubLocator { Pending = { ["token@x.com"] = Active, [Email] = Active } };

        var result = await ResolveAsync(locator, profiles: new StubProfiles(null));

        result.Outcome.Should().Be(TenantResolutionOutcome.NoMembership);
        locator.Lookups.Should().Equal(Sub);
    }

    [Theory]
    [InlineData(TenantStatus.Suspended)]
    [InlineData(TenantStatus.Archived)]
    public async Task AnInactiveTenant_IsNotResolved(TenantStatus status)
    {
        var location = new MembershipLocation(TenantId, status);

        foreach (var locator in new[]
                 {
                     new StubLocator { BySubject = { [Sub] = location } },
                     new StubLocator { Pending = { [Email] = location } }
                 })
        {
            var result = await ResolveAsync(locator);

            result.Outcome.Should().Be(TenantResolutionOutcome.TenantNotActive);
            result.TenantId.Should().Be(Guid.Empty);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task NoSubject_AsksNothingAndGetsNoTenant(string? sub)
    {
        var locator = new StubLocator { Pending = { [Email] = Active } };

        var result = await ResolveAsync(locator, sub);

        result.Outcome.Should().Be(TenantResolutionOutcome.NoMembership);
        locator.Lookups.Should().BeEmpty();
    }

    // ── The tenant code ──────────────────────────────────────────────────────

    [Theory]
    [InlineData("acme")]
    [InlineData("acme-2")]
    [InlineData("3m")]
    public void AShortLowerCaseCode_IsAccepted(string code) =>
        Tenant.Create(code, "Acme").Code.Should().Be(code);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("a")]
    [InlineData("Acme")]
    [InlineData("acme corp")]
    [InlineData("-acme")]
    [InlineData("acme-")]
    [InlineData("acme\n")]
    [InlineData("a2345678901234567890123456789012345678901")]
    public void AnyOtherCode_IsRefused(string? code)
    {
        var act = () => Tenant.Create(code!, "Acme");
        act.Should().Throw<DomainException>();
    }

    // ── TenantScope: the only sanctioned non-request tenant source ────────────

    [Fact]
    public void TenantScope_RestoresThePreviousValueOnDispose()
    {
        TenantScope.CurrentTenantId.Should().BeNull();
        var outer = Guid.NewGuid();

        using (TenantScope.For(outer))
        {
            TenantScope.CurrentTenantId.Should().Be(outer);

            var inner = Guid.NewGuid();
            using (TenantScope.For(inner))
                TenantScope.CurrentTenantId.Should().Be(inner);

            TenantScope.CurrentTenantId.Should().Be(outer);
        }

        TenantScope.CurrentTenantId.Should().BeNull();
    }

    [Fact]
    public void TenantScope_RejectsTheEmptyTenant()
    {
        // Guid.Empty is the "no tenant" sentinel the query filter relies on to
        // match nothing; allowing it as a scope would invert that meaning.
        var act = () => TenantScope.For(Guid.Empty);
        act.Should().Throw<ArgumentException>();
    }
}
