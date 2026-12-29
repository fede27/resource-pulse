namespace TimeSloth.Domain.Events;

/// <summary>
/// Somebody should be told they have been invited: raised by the invite itself, by a
/// correction of its address, and when it is asked again.
/// </summary>
/// <remarks>
/// Carries the id and not the address: whoever acts on it reads the membership as it is
/// by then, and may find it revoked, or already claimed.
/// </remarks>
public sealed record MembershipInvited(Guid MembershipId, DateTimeOffset OccurredAt) : IDomainEvent;
