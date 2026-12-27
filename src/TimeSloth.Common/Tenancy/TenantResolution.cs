namespace TimeSloth.Common.Tenancy;

/// <summary>
/// Why a tenant resolution succeeded or failed. No outcome but
/// <see cref="Resolved"/> ever yields a tenant: there is no default one (ADR-0040).
/// </summary>
public enum TenantResolutionOutcome
{
    /// <summary>The caller's membership is in an active tenant.</summary>
    Resolved,

    /// <summary>
    /// The caller holds no membership and no invite awaits their verified address.
    /// Not an error of the request: it goes on with no tenant, so that
    /// <c>GET /api/me</c> can say "you have no access".
    /// </summary>
    NoMembership,

    /// <summary>The caller's tenant is suspended or archived.</summary>
    TenantNotActive
}

/// <summary>
/// Which tenant the caller belongs to. <see cref="TenantId"/> is meaningful only
/// when <see cref="IsResolved"/>.
/// </summary>
public sealed record TenantResolution(TenantResolutionOutcome Outcome, Guid TenantId)
{
    public bool IsResolved => Outcome == TenantResolutionOutcome.Resolved;

    public static TenantResolution Resolved(Guid tenantId) =>
        new(TenantResolutionOutcome.Resolved, tenantId);

    public static readonly TenantResolution NoMembership =
        new(TenantResolutionOutcome.NoMembership, Guid.Empty);

    public static readonly TenantResolution TenantNotActive =
        new(TenantResolutionOutcome.TenantNotActive, Guid.Empty);
}
