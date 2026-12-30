using TimeSloth.Domain.Tenancy;

namespace TimeSloth.Domain.Tests.Tenancy;

public class TenantSeatsTests
{
    [Fact]
    public void ATenantHasFiveSeats_UnlessToldOtherwise()
    {
        Tenant.Create("acme", "Acme").MaxMembers.Should().Be(5);
        Tenant.Create("acme", "Acme", 12).MaxMembers.Should().Be(12);
    }

    // Below what is in use included: nobody is removed, so the aggregate cannot object.
    [Fact]
    public void TheLimitMoves_ButNeverToNobody()
    {
        var tenant = Tenant.Create("acme", "Acme");
        tenant.ChangeMaxMembers(1);
        tenant.MaxMembers.Should().Be(1);

        FluentActions.Invoking(() => tenant.ChangeMaxMembers(0)).Should().Throw<DomainException>();
        FluentActions.Invoking(() => Tenant.Create("acme", "Acme", 0)).Should().Throw<DomainException>();
    }
}
