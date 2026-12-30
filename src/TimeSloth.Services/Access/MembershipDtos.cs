using TimeSloth.Domain.Access;

namespace TimeSloth.Services.Access;

/// <summary>Who is in the tenant, and how many may be. A seat is a row, pending ones included.</summary>
public sealed class MembershipListDto
{
    /// <summary>May be lower than the number of members: nobody is removed when it is lowered.</summary>
    public int MaxMembers { get; init; }

    public IReadOnlyList<MembershipReadDto> Members { get; init; } = [];
}

public sealed class MembershipReadDto
{
    public Guid Id { get; init; }
    public string Email { get; init; } = string.Empty;

    /// <summary>Known only after the first sign-in.</summary>
    public string? DisplayName { get; init; }

    public AppRole Role { get; init; }

    /// <summary>True while nobody has signed in against this grant yet.</summary>
    public bool IsPending { get; init; }

    /// <summary>
    /// The planned person this user is, if any. Membership and Resource are different
    /// things — most planned people never sign in — so this is frequently null and that
    /// is not a defect.
    /// </summary>
    public Guid? ResourceId { get; init; }

    public string? ResourceName { get; init; }

    /// <summary>True when this row is the caller's own membership.</summary>
    public bool IsSelf { get; init; }

    /// <summary>Null for a member, and for an invite whose mail nobody recorded.</summary>
    public InvitationMailState? InvitationMail { get; init; }

    /// <summary>When the invite was made.</summary>
    public DateTime CreatedAt { get; init; }

    public DateTime? UpdatedAt { get; init; }
}

public sealed class InviteMembershipDto
{
    public string Email { get; init; } = string.Empty;
    public AppRole Role { get; init; } = AppRole.Viewer;
    public Guid? ResourceId { get; init; }
}

/// <summary>Both at once, because the page saves them at once. A null person means none.</summary>
public sealed class UpdateMembershipDto
{
    public AppRole Role { get; init; }
    public Guid? ResourceId { get; init; }
}

public sealed class CorrectInviteAddressDto
{
    public string Email { get; init; } = string.Empty;
}
