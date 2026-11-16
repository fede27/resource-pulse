using TimeSloth.Domain.Access;

namespace TimeSloth.Seeding;

/// <summary>
/// What differs between the places the demo dataset is written: who may sign in to
/// it, and which person (if any) stands for the signed-in user.
/// </summary>
/// <param name="Memberships">The grants to write; existing emails are left alone.</param>
/// <param name="LinkedUserSub">
/// The subject linked to one baseline resource, or null for none. Development links
/// the FakeAuth subject; a deployed tenant has no subject to link until somebody
/// has signed in.
/// </param>
public sealed record DemoSeedOptions(
    IReadOnlyList<MembershipGrant> Memberships,
    string? LinkedUserSub = null);

/// <summary>One grant of the demo tenant (ADR-0030).</summary>
/// <param name="Email">The invite key.</param>
/// <param name="Role">The application role granted.</param>
/// <param name="ClaimedBySub">
/// The subject that already holds it, or null for a pending invite claimed at first
/// sign-in — the only option on a real identity provider, which mints the subject
/// only then.
/// </param>
/// <param name="DisplayName">Shown for a claimed grant; defaults to the email.</param>
public sealed record MembershipGrant(
    string Email,
    AppRole Role,
    string? ClaimedBySub = null,
    string? DisplayName = null);
