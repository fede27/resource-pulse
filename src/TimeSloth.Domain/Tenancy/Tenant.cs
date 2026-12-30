using System.Text.RegularExpressions;
using TimeSloth.Common.Domain;

namespace TimeSloth.Domain.Tenancy;

public enum TenantStatus
{
    Active,
    Suspended,
    Archived
}

/// <summary>
/// A customer, as WE know it: a row of the control-plane registry. The identity
/// provider knows nothing of tenants — which one a person belongs to is said by their
/// membership (ADR-0040).
/// </summary>
/// <remarks>
/// Deliberately NOT <see cref="IAuditable"/>: tenants are provisioned by machine
/// (<c>TimeSloth.Ops</c>, the dev startup) outside any authenticated user context, and
/// <c>AuditInterceptor</c> hard-fails on an empty subject. Timestamps are kept by the
/// aggregate itself.
/// </remarks>
public sealed partial class Tenant : Entity<Guid>
{
    public const int MaxCodeLength = 40;

    /// <summary>What a new tenant gets unless told otherwise: one Owner and four Planners, typically.</summary>
    public const int DefaultMaxMembers = 5;

    /// <summary>
    /// The short unique name an operator types (<c>acme</c>). A label for people: the
    /// key of every row is the id, and no request ever carries the code.
    /// </summary>
    public string Code { get; private set; } = string.Empty;

    public string Name { get; private set; } = string.Empty;
    public TenantStatus Status { get; private set; } = TenantStatus.Active;

    /// <summary>
    /// How many memberships the tenant may hold, pending invites included (ADR-0042).
    /// Here and not in the tenant's own configuration: the application can only read it.
    /// </summary>
    public int MaxMembers { get; private set; } = DefaultMaxMembers;

    public DateTime CreatedAt { get; private set; }
    public DateTime? UpdatedAt { get; private set; }

    private Tenant() { }

    public static Tenant Create(string code, string name, int maxMembers = DefaultMaxMembers)
    {
        // Refused rather than normalized: the code typed is the code that will be
        // typed again, so it must not come out different from what went in.
        if (code is null || !CodePattern().IsMatch(code))
            throw new DomainException(
                $"'{code}' is not a valid tenant code: 2 to {MaxCodeLength} lower-case letters, digits " +
                "or hyphens, starting and ending with a letter or a digit.");

        var trimmedName = (name ?? string.Empty).Trim();
        if (trimmedName.Length == 0)
            throw new DomainException("Tenant name must not be empty.");

        return new Tenant
        {
            Id = Guid.NewGuid(),
            Code = code,
            Name = trimmedName,
            Status = TenantStatus.Active,
            MaxMembers = Seats(maxMembers),
            CreatedAt = DateTime.UtcNow
        };
    }

    public void Rename(string name)
    {
        var trimmed = (name ?? string.Empty).Trim();
        if (trimmed.Length == 0)
            throw new DomainException("Tenant name must not be empty.");
        Name = trimmed;
        Touch();
    }

    /// <summary>
    /// May go below what is in use: nobody is removed, new invites wait for a free seat.
    /// </summary>
    public void ChangeMaxMembers(int maxMembers)
    {
        MaxMembers = Seats(maxMembers);
        Touch();
    }

    private static int Seats(int maxMembers) => maxMembers >= 1
        ? maxMembers
        : throw new DomainException("A tenant needs at least one seat, for its Owner.");

    public void Activate() { Status = TenantStatus.Active; Touch(); }
    public void Suspend() { Status = TenantStatus.Suspended; Touch(); }
    public void Archive() { Status = TenantStatus.Archived; Touch(); }

    private void Touch() => UpdatedAt = DateTime.UtcNow;

    // \z, not $: the latter would accept a trailing newline.
    [GeneratedRegex(@"^[a-z0-9][a-z0-9-]{0,38}[a-z0-9]\z")]
    private static partial Regex CodePattern();
}
