using Microsoft.EntityFrameworkCore;
using TimeSloth.Common.Auth;
using TimeSloth.Common.Domain;
using TimeSloth.Common.Results;
using TimeSloth.Common.Tenancy;
using TimeSloth.Domain.Access;
using TimeSloth.Persistence;
using TimeSloth.Persistence.ControlPlane;
using TimeSloth.Persistence.Tenancy;

namespace TimeSloth.Services.Access;

/// <summary>
/// Administers who may act in this tenant (ADR-0030, ADR-0042).
/// </summary>
/// <remarks>
/// The guards live here rather than on the aggregate, because all of them are statements
/// about the <i>set</i> of memberships or about the caller — neither is knowable from a
/// single <see cref="Membership"/>. For the same reason every change goes through
/// <see cref="MembershipSet"/>, one at a time.
/// </remarks>
public sealed class MembershipService(
    TimeSlothDbContext db,
    ControlPlaneDbContext controlPlane,
    ITenantContext tenant,
    ICurrentUserAccessor currentUser,
    TimeProvider clock) : IMembershipService
{
    public async Task<ServiceResult<MembershipListDto>> GetAllAsync(CancellationToken ct = default)
    {
        var rows = await db.Memberships.AsNoTracking().OrderBy(m => m.Email).ToListAsync(ct);

        return ServiceResult<MembershipListDto>.Success(new MembershipListDto
        {
            MaxMembers = await MaxMembersAsync(ct),
            Members = await ToDtosAsync(rows, ct)
        });
    }

    public Task<ServiceResult<MembershipReadDto>> InviteAsync(InviteMembershipDto dto, CancellationToken ct = default) =>
        db.ChangeMembershipSetAsync(async () =>
        {
            Membership membership;
            try
            {
                membership = Membership.Invite(dto.Email, dto.Role, currentUser.User.Sub);
            }
            catch (DomainException ex)
            {
                return ServiceResult<MembershipReadDto>.Conflict(ex);
            }

            if (await AddressInUseAsync(membership.Email, ct) is { } taken) return Refused(taken);

            var (used, max) = (await db.Memberships.CountAsync(ct), await MaxMembersAsync(ct));
            if (used >= max)
                return Refused(ServiceError.Conflict(
                    ProblemCode.SeatLimitReached,
                    $"The tenant holds {used} of {max} members, invites included.",
                    new Dictionary<string, object?> { ["used"] = used, ["max"] = max }));

            if (await MailLimitAsync(ct) is { } tooMany) return Refused(tooMany);
            if (await LinkAsync(membership, dto.ResourceId, ct) is { } unlinkable) return Refused(unlinkable);

            db.Memberships.Add(membership);
            return await SaveAddressAsync(membership, ct);
        }, ct);

    public Task<ServiceResult<MembershipReadDto>> UpdateAsync(Guid id, UpdateMembershipDto dto, CancellationToken ct = default) =>
        db.ChangeMembershipSetAsync(async () =>
        {
            if (await FindAsync(id, ct) is not { } membership) return NotFound(id);

            // Their own person they may link, or a tenant with one Owner never could.
            if (IsSelf(membership) && dto.Role != membership.Role)
                return ServiceResult<MembershipReadDto>.Conflict(
                    "You cannot change your own role. Ask another owner to do it.");

            if (await WouldRemoveLastOwnerAsync(membership, dto.Role, ct)) return Refused(LastOwner);
            if (await LinkAsync(membership, dto.ResourceId, ct) is { } unlinkable) return Refused(unlinkable);

            membership.ChangeRole(dto.Role, currentUser.User.Sub);
            await db.SaveChangesAsync(ct);
            return await OneAsync(membership, ct);
        }, ct);

    public Task<ServiceResult<MembershipReadDto>> ResendInviteAsync(Guid id, CancellationToken ct = default) =>
        db.ChangeMembershipSetAsync(async () =>
        {
            if (await FindAsync(id, ct) is not { } membership) return NotFound(id);
            if (!membership.IsPending) return Refused(AlreadyAccepted(membership));
            if (await MailLimitAsync(ct) is { } tooMany) return Refused(tooMany);

            membership.ResendInvite();
            await db.SaveChangesAsync(ct);
            return await OneAsync(membership, ct);
        }, ct);

    public Task<ServiceResult<MembershipReadDto>> CorrectAddressAsync(
        Guid id, CorrectInviteAddressDto dto, CancellationToken ct = default) =>
        db.ChangeMembershipSetAsync(async () =>
        {
            if (await FindAsync(id, ct) is not { } membership) return NotFound(id);
            if (!membership.IsPending) return Refused(AlreadyAccepted(membership));

            var address = dto.Email.Trim();
            if (await AddressInUseAsync(address, ct, except: id) is { } taken) return Refused(taken);
            if (await MailLimitAsync(ct) is { } tooMany) return Refused(tooMany);

            try
            {
                membership.ChangeEmail(address);
            }
            catch (DomainException ex)
            {
                return ServiceResult<MembershipReadDto>.Conflict(ex);
            }

            return await SaveAddressAsync(membership, ct);
        }, ct);

    public Task<ServiceResult<Unit>> RevokeAsync(Guid id, CancellationToken ct = default) =>
        db.ChangeMembershipSetAsync(async () =>
        {
            if (await FindAsync(id, ct) is not { } membership)
                return ServiceResult.NotFound($"Membership {id} not found.");

            if (IsSelf(membership))
                return ServiceResult.Conflict(
                    "You cannot revoke your own membership. Ask another owner to do it.");

            if (await WouldRemoveLastOwnerAsync(membership, newRole: null, ct))
                return ServiceResult<Unit>.Failure(LastOwner);

            db.Memberships.Remove(membership);
            await db.SaveChangesAsync(ct);
            return ServiceResult.Ok();
        }, ct);

    // ── The rules ────────────────────────────────────────────────────────────

    private bool IsSelf(Membership membership) =>
        membership.UserSub is not null &&
        membership.UserSub == currentUser.User.Sub;

    /// <summary>
    /// Whether demoting (<paramref name="newRole"/> set) or removing (null) this
    /// membership would leave the tenant with no owner — and therefore with nobody
    /// who can ever grant one again. Pending owner invites count: they are a grant
    /// somebody made, and re-inviting is always available if one goes unclaimed.
    /// </summary>
    private async Task<bool> WouldRemoveLastOwnerAsync(
        Membership membership,
        AppRole? newRole,
        CancellationToken ct)
    {
        if (membership.Role != AppRole.Owner) return false;
        if (newRole == AppRole.Owner) return false;

        var owners = await db.Memberships.CountAsync(m => m.Role == AppRole.Owner, ct);
        return owners <= 1;
    }

    private async Task<ServiceError?> AddressInUseAsync(string address, CancellationToken ct, Guid? except = null)
    {
        // Compared here as citext does, for the in-memory provider of the tests.
        var lower = address.ToLowerInvariant();
        var here = await db.Memberships.AsNoTracking()
            .FirstOrDefaultAsync(m => m.Email.ToLower() == lower && m.Id != except, ct);

        return here is null ? null : ServiceError.Conflict(
            ProblemCode.MembershipExists,
            $"'{here.Email}' already has a membership in this tenant.",
            new Dictionary<string, object?>
            {
                ["membershipId"] = here.Id,
                ["pending"] = here.IsPending,
                ["name"] = here.DisplayName ?? here.Email
            });
    }

    private async Task<ServiceError?> MailLimitAsync(CancellationToken ct) =>
        !await db.IsOverDailyLimitAsync(clock.GetUtcNow().UtcDateTime, ct) ? null : ServiceError.Conflict(
            ProblemCode.InvitationMailLimitReached,
            $"The tenant has asked for {InvitationMails.DailyLimit} invitation mails in the last 24 hours.",
            new Dictionary<string, object?> { ["max"] = InvitationMails.DailyLimit });

    private async Task<ServiceError?> LinkAsync(Membership membership, Guid? resourceId, CancellationToken ct)
    {
        if (resourceId is { } id && id != membership.ResourceId)
        {
            // Read through the tenant's filter: the foreign key alone would accept a
            // person of another tenant.
            var name = await db.Resources.Where(r => r.Id == id).Select(r => r.Name).FirstOrDefaultAsync(ct);
            if (name is null) return ServiceError.NotFound($"Resource {id} not found.");

            if (await db.Memberships.AnyAsync(m => m.ResourceId == id && m.Id != membership.Id, ct))
                return ServiceError.Conflict(
                    ProblemCode.PersonAlreadyLinked,
                    $"'{name}' is already linked to another member.",
                    new Dictionary<string, object?> { ["person"] = name });
        }

        membership.LinkToResource(resourceId);
        return null;
    }

    private static readonly ServiceError LastOwner = ServiceError.Conflict(
        ProblemCode.LastOwnerRequired,
        "This is the last owner of the tenant. Promote another member to owner first.",
        new Dictionary<string, object?>());

    private static ServiceError AlreadyAccepted(Membership membership) => ServiceError.Conflict(
        ProblemCode.InviteAlreadyAccepted,
        $"'{membership.Email}' has already signed in: the invite is no longer pending.",
        new Dictionary<string, object?> { ["email"] = membership.Email });

    // ── Shared ───────────────────────────────────────────────────────────────

    private Task<Membership?> FindAsync(Guid id, CancellationToken ct) =>
        db.Memberships.FirstOrDefaultAsync(m => m.Id == id, ct);

    private static ServiceResult<MembershipReadDto> NotFound(Guid id) =>
        ServiceResult<MembershipReadDto>.NotFound($"Membership {id} not found.");

    private static ServiceResult<MembershipReadDto> Refused(ServiceError error) =>
        ServiceResult<MembershipReadDto>.Failure(error);

    /// <summary>
    /// Addresses are unique across tenants (ADR-0040). One used in THIS tenant was already
    /// refused by name, so what is left is one this owner must not learn about.
    /// </summary>
    private async Task<ServiceResult<MembershipReadDto>> SaveAddressAsync(Membership membership, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.IsUniqueViolation())
        {
            db.ChangeTracker.Clear();
            return Refused(ServiceError.Conflict(
                ProblemCode.InviteAddressRefused,
                $"'{membership.Email}' cannot be invited.",
                new Dictionary<string, object?> { ["email"] = membership.Email }));
        }

        return await OneAsync(membership, ct);
    }

    private async Task<int> MaxMembersAsync(CancellationToken ct)
    {
        var tenantId = tenant.TenantId;
        return await controlPlane.Tenants.AsNoTracking()
            .Where(t => t.Id == tenantId)
            .Select(t => t.MaxMembers)
            .SingleAsync(ct);
    }

    private async Task<ServiceResult<MembershipReadDto>> OneAsync(Membership membership, CancellationToken ct) =>
        ServiceResult<MembershipReadDto>.Success((await ToDtosAsync([membership], ct))[0]);

    private async Task<IReadOnlyList<MembershipReadDto>> ToDtosAsync(IReadOnlyList<Membership> rows, CancellationToken ct)
    {
        // One query for the whole page rather than one per row (pattern of ADR-0024).
        var linked = rows.Select(m => m.ResourceId).OfType<Guid>().ToList();
        var names = linked.Count == 0
            ? []
            : await db.Resources.AsNoTracking()
                .Where(r => linked.Contains(r.Id))
                .ToDictionaryAsync(r => r.Id, r => r.Name, ct);

        var pending = rows.Where(m => m.IsPending).ToList();
        var mails = pending.Count == 0
            ? []
            : await db.ReadStatesAsync(pending.Min(m => m.CreatedAt), ct);

        return [.. rows.Select(m => new MembershipReadDto
        {
            Id = m.Id,
            Email = m.Email,
            DisplayName = m.DisplayName,
            Role = m.Role,
            IsPending = m.IsPending,
            ResourceId = m.ResourceId,
            ResourceName = m.ResourceId is { } id ? names.GetValueOrDefault(id) : null,
            IsSelf = IsSelf(m),
            InvitationMail = m.IsPending && mails.TryGetValue(m.Id, out var state) ? state : null,
            CreatedAt = m.CreatedAt,
            UpdatedAt = m.UpdatedAt
        })];
    }
}
