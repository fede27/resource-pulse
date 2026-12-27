using TimeSloth.Common.Tenancy;

namespace TimeSloth.Services.Tenancy;

/// <summary>
/// Finds the tenant of the authenticated caller: the one their membership is in
/// (ADR-0040).
/// </summary>
public interface ITenantResolver
{
    /// <summary>
    /// Resolves the tenant from the validated identity alone: no header, route value,
    /// subdomain or token claim beyond the subject has a say.
    /// </summary>
    Task<TenantResolution> ResolveAsync(CancellationToken ct = default);
}
