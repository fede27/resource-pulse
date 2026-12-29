using FluentAssertions;
using TimeSloth.Common.Domain;
using TimeSloth.Domain.Access;
using TimeSloth.Domain.Events;

namespace TimeSloth.Domain.Tests.Access;

// The one domain event somebody acts on (ADR-0041): each of these is a mail.
public class MembershipInvitedTests
{
    private static Membership Quiet()
    {
        var m = Membership.Invite("anna@example.com", AppRole.Viewer);
        m.ClearDomainEvents();
        return m;
    }

    [Fact]
    public void Invite_AnnouncesItself()
    {
        var m = Membership.Invite("anna@example.com", AppRole.Viewer);

        m.DomainEvents.Should().ContainSingle()
            .Which.Should().BeOfType<MembershipInvited>()
            .Which.MembershipId.Should().Be(m.Id);
    }

    [Fact]
    public void ResendInvite_AnnouncesAgain()
    {
        var m = Quiet();
        m.ResendInvite();
        m.DomainEvents.Should().ContainSingle();
    }

    [Fact]
    public void ResendInvite_OnceSignedIn_IsRefused()
    {
        var m = Quiet();
        m.ClaimBy("sub");
        FluentActions.Invoking(m.ResendInvite).Should().Throw<DomainException>();
    }

    [Fact]
    public void CorrectingTheAddress_AnnouncesToTheNewOne_UnlessNothingChanged()
    {
        var m = Quiet();
        m.ChangeEmail("anna@example.com");
        m.DomainEvents.Should().BeEmpty();

        m.ChangeEmail("anna@example.org");
        m.DomainEvents.Should().ContainSingle();
    }

    [Fact]
    public void ClaimingAndChangingRole_SendNothing()
    {
        var m = Quiet();
        m.ChangeRole(AppRole.Planner);
        m.ClaimBy("sub");
        m.DomainEvents.Should().BeEmpty();
    }
}
