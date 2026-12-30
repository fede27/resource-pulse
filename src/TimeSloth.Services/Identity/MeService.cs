using Microsoft.EntityFrameworkCore;
using TimeSloth.Common.Auth;
using TimeSloth.Common.Results;
using TimeSloth.Common.Tenancy;
using TimeSloth.Persistence;
using TimeSloth.Persistence.ControlPlane;
using TimeSloth.Services.Access;

namespace TimeSloth.Services.Identity;

// Resolves "who am I" for the frontend (gap #8 / ADR-0024): auth subject + the
// linked Resource (by the membership, ADR-0042) + job role + the application role
// this account holds in the tenant (ADR-0030). Read-only; no storage.
public sealed class MeService(
    ICurrentUserAccessor currentUser,
    ICurrentAccess currentAccess,
    IVerifiedProfileSource profiles,
    TimeSlothDbContext db,
    ControlPlaneDbContext controlPlane,
    ITenantContext tenant) : IMeService
{
    public async Task<ServiceResult<MeDto>> GetAsync(CancellationToken ct = default)
    {
        if (!currentUser.IsAuthenticated)
            return ServiceResult<MeDto>.Success(new MeDto { IsAuthenticated = false });

        var user = currentUser.User;

        // A non-member reaches this method by design: the endpoint is exempt from
        // the membership requirement precisely so the client can render "you have
        // no access here" instead of a blank screen (ADR-0030).
        var resourceId = await db.ResourceIdOfUserAsync(user.Sub, ct);
        var resource = await db.Resources.AsNoTracking()
            .Where(r => r.Id == resourceId)
            .Select(r => new { r.Id, r.RoleId, r.Name })
            .FirstOrDefaultAsync(ct);

        string? roleName = null;
        if (resource?.RoleId is { } roleId)
            roleName = await db.Roles.AsNoTracking()
                .Where(r => r.Id == roleId)
                .Select(r => r.Name)
                .FirstOrDefaultAsync(ct);

        // The registry is not tenant-filtered, so the resolved tenant IS the filter.
        string? tenantName = null;
        if (currentAccess.IsMember && tenant.IsResolved)
        {
            var tenantId = tenant.TenantId;
            tenantName = await controlPlane.Tenants.AsNoTracking()
                .Where(t => t.Id == tenantId)
                .Select(t => t.Name)
                .FirstOrDefaultAsync(ct);
        }

        // The access token carries neither email nor name with Zitadel: both come
        // from the identity provider's verified profile (IVerifiedProfileSource).
        // The address shown is the one an invite must use, so an unverified one is
        // not shown at all — it could not claim anything.
        var profile = await profiles.GetAsync(ct);
        var name = string.IsNullOrWhiteSpace(user.Name) ? profile?.Name ?? string.Empty : user.Name;

        return ServiceResult<MeDto>.Success(new MeDto
        {
            IsAuthenticated = true,
            Sub = user.Sub,
            Email = profile?.Email ?? string.Empty,
            Name = resource?.Name ?? name,
            ResourceId = resource?.Id,
            RoleId = resource?.RoleId,
            RoleName = roleName,
            IsMember = currentAccess.IsMember,
            AccessRole = currentAccess.Role,
            TenantName = tenantName
        });
    }
}
