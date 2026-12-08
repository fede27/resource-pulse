using Microsoft.EntityFrameworkCore;
using TimeSloth.Domain.Tenancy;
using TimeSloth.Persistence.ControlPlane;

namespace TimeSloth.Persistence;

/// <summary>
/// The work that runs on the <b>owner</b> connection (ADR-0029): schema migrations
/// and the control-plane tenant registry.
/// </summary>
/// <remarks>
/// <para>
/// The application role has no DDL rights and only reads the registry, so neither
/// job can go through the contexts a host registers. These short-lived contexts are
/// built by hand against the owner credentials for exactly that reason, and for
/// nothing else — tenant data is never written through them.
/// </para>
/// <para>
/// Two callers: the API at Development startup and <c>TimeSloth.Ops</c> on a
/// deployed database. Migrating is therefore one code path in both places, which is
/// what makes the dev loop a rehearsal of the deploy.
/// </para>
/// </remarks>
public static class OwnerDatabase
{
    /// <summary>Applies the pending migrations: control plane first, then the domain.</summary>
    public static async Task MigrateAsync(string ownerConnectionString, CancellationToken ct = default)
    {
        await using (var control = CreateControlPlaneContext(ownerConnectionString))
            await control.Database.MigrateAsync(ct);

        await using (var domain = CreateDomainContext(ownerConnectionString))
            await domain.Database.MigrateAsync(ct);
    }

    /// <summary>
    /// Returns the tenant mapped to <paramref name="identityOrganizationId"/>, creating
    /// it if absent. The organization id is the natural key, so a re-run reuses the
    /// same tenant; the name of an existing tenant is never rewritten.
    /// </summary>
    public static async Task<(Guid TenantId, bool Created)> EnsureTenantAsync(
        string ownerConnectionString,
        string identityOrganizationId,
        string name,
        CancellationToken ct = default)
    {
        await using var control = CreateControlPlaneContext(ownerConnectionString);

        var existing = await control.Tenants
            .FirstOrDefaultAsync(t => t.IdentityOrganizationId == identityOrganizationId, ct);
        if (existing is not null) return (existing.Id, false);

        var tenant = Tenant.Create(identityOrganizationId, name);
        control.Tenants.Add(tenant);
        await control.SaveChangesAsync(ct);
        return (tenant.Id, true);
    }

    /// <summary>
    /// Re-points the tenant mapped to <paramref name="fromOrganizationId"/> at
    /// <paramref name="toOrganizationId"/> (ADR-0029: the organization id is a lookup
    /// key, so the tenant id and every planning row stay where they are).
    /// </summary>
    /// <returns>
    /// The tenant and whether this call moved it; <c>null</c> when neither
    /// organization is mapped. Idempotent: once the target is mapped, a re-run
    /// changes nothing — even if the old key no longer exists.
    /// </returns>
    /// <exception cref="InvalidOperationException">
    /// Both organizations are mapped, to different tenants: relinking would leave two
    /// tenants on one organization, which the unique index refuses anyway. That is a
    /// decision for a person, not for a re-run.
    /// </exception>
    public static async Task<(Guid TenantId, bool Moved)?> RelinkTenantAsync(
        string ownerConnectionString,
        string fromOrganizationId,
        string toOrganizationId,
        CancellationToken ct = default)
    {
        await using var control = CreateControlPlaneContext(ownerConnectionString);

        var target = await control.Tenants
            .FirstOrDefaultAsync(t => t.IdentityOrganizationId == toOrganizationId, ct);
        var source = await control.Tenants
            .FirstOrDefaultAsync(t => t.IdentityOrganizationId == fromOrganizationId, ct);

        if (target is not null && source is not null && target.Id != source.Id)
            throw new InvalidOperationException(
                $"Organization {toOrganizationId} is already mapped to tenant {target.Id}, and " +
                $"{fromOrganizationId} to tenant {source.Id}. Relinking would map two tenants to one " +
                "organization; decide which one survives by hand.");

        if (target is not null) return (target.Id, false);
        if (source is null) return null;

        source.RelinkIdentityOrganization(toOrganizationId);
        await control.SaveChangesAsync(ct);
        return (source.Id, true);
    }

    /// <summary>The tenant mapped to <paramref name="identityOrganizationId"/>, or null.</summary>
    public static async Task<Guid?> FindTenantAsync(
        string ownerConnectionString,
        string identityOrganizationId,
        CancellationToken ct = default)
    {
        await using var control = CreateControlPlaneContext(ownerConnectionString);

        return await control.Tenants
            .Where(t => t.IdentityOrganizationId == identityOrganizationId)
            .Select(t => (Guid?)t.Id)
            .FirstOrDefaultAsync(ct);
    }

    public static ControlPlaneDbContext CreateControlPlaneContext(string connectionString) =>
        new(new DbContextOptionsBuilder<ControlPlaneDbContext>()
            .UseNpgsql(connectionString, npgsql => npgsql.MigrationsHistoryTable(
                "__ef_migrations_history", ControlPlaneDbContext.SchemaName))
            .UseSnakeCaseNamingConvention()
            .Options);

    public static TimeSlothDbContext CreateDomainContext(string connectionString) =>
        new(new DbContextOptionsBuilder<TimeSlothDbContext>()
            .UseNpgsql(connectionString)
            .UseSnakeCaseNamingConvention()
            .Options);
}
