using TimeSloth.Common.Results;

namespace TimeSloth.Services.Access;

public interface IMembershipService
{
    Task<ServiceResult<MembershipListDto>> GetAllAsync(CancellationToken ct = default);

    Task<ServiceResult<MembershipReadDto>> InviteAsync(InviteMembershipDto dto, CancellationToken ct = default);

    /// <summary>Changes the access level and the linked person.</summary>
    Task<ServiceResult<MembershipReadDto>> UpdateAsync(Guid id, UpdateMembershipDto dto, CancellationToken ct = default);

    /// <summary>Has the invitation mailed again.</summary>
    Task<ServiceResult<MembershipReadDto>> ResendInviteAsync(Guid id, CancellationToken ct = default);

    /// <summary>Re-points a pending invite, for one sent to the wrong address.</summary>
    Task<ServiceResult<MembershipReadDto>> CorrectAddressAsync(Guid id, CorrectInviteAddressDto dto, CancellationToken ct = default);

    Task<ServiceResult<Unit>> RevokeAsync(Guid id, CancellationToken ct = default);
}
