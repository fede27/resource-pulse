using TimeSloth.Common.Auth;
using TimeSloth.Common.Tenancy;
using TimeSloth.Domain.Tenancy;
using TimeSloth.Persistence.Tenancy;
using TimeSloth.Services.Access;

namespace TimeSloth.Services.Tenancy;

/// <summary>
/// Person -> tenant, through our own membership store (ADR-0040).
/// </summary>
/// <remarks>
/// <para>
/// The identity provider says who the caller is and nothing about where they belong:
/// its organizations mean nothing here. A bound subject is looked up first; only for
/// one that matches nothing is the <b>verified</b> address asked for, to find the
/// invite it is about to claim. Claiming is <see cref="AccessResolver"/>'s job, inside
/// the tenant found here.
/// </para>
/// <para>
/// Fail-close throughout: no default tenant, no "the only tenant wins", no
/// provisioning at first sign-in.
/// </para>
/// </remarks>
public sealed class TenantResolver(
    ICurrentUserAccessor currentUser,
    IVerifiedProfileSource profiles,
    IMembershipLocator memberships) : ITenantResolver
{
    public async Task<TenantResolution> ResolveAsync(CancellationToken ct = default)
    {
        if (!currentUser.IsAuthenticated || string.IsNullOrWhiteSpace(currentUser.User.Sub))
            return TenantResolution.NoMembership;

        var sub = currentUser.User.Sub;
        var location = await memberships.FindBySubjectAsync(sub, ct);

        if (location is null && await profiles.GetAsync(ct) is { Email: { Length: > 0 } email })
        {
            location = await memberships.FindPendingInviteAsync(email, ct)
                       // A concurrent request of the same first sign-in may have claimed
                       // the invite between the two lookups: it is bound to us now.
                       ?? await memberships.FindBySubjectAsync(sub, ct);
        }

        return location switch
        {
            null => TenantResolution.NoMembership,
            { Status: not TenantStatus.Active } => TenantResolution.TenantNotActive,
            _ => TenantResolution.Resolved(location.TenantId)
        };
    }
}
