using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TimeSloth.Common.Tenancy;
using TimeSloth.Domain.Access;
using TimeSloth.Persistence;
using TimeSloth.Seeding;

namespace TimeSloth.Ops;

/// <summary>
/// The commands that write a tenant: its row in the control plane (owner
/// connection) and its data (application connection, under row-level security).
/// </summary>
public static class TenantCommands
{
    /// <summary>
    /// Registers the tenant against an identity organization. Idempotent on the
    /// organization id, which is a lookup key and never the tenant id (ADR-0029): a
    /// placeholder can be re-pointed to the real organization later without
    /// touching a row of tenant data.
    /// </summary>
    public static async Task<int> RegisterTenantAsync(OpsConnections connections, string organizationId, string name)
    {
        Report.Section("Tenant");
        var report = new Report();

        var (tenantId, created) = await OwnerDatabase.EnsureTenantAsync(connections.Owner, organizationId, name);
        report.Ok(created
            ? $"Registered tenant {tenantId} '{name}' for organization {organizationId}"
            : $"Tenant {tenantId} already mapped to organization {organizationId} (left unchanged)");

        return report.ExitCode;
    }

    /// <summary>
    /// Re-points the tenant from a placeholder (or former) organization to the real
    /// one. Only the lookup key changes; no tenant data is touched. Idempotent: once
    /// the target organization is mapped, it reports so and writes nothing.
    /// </summary>
    public static async Task<int> RelinkTenantAsync(OpsConnections connections, string fromOrganizationId, string toOrganizationId)
    {
        Report.Section("Tenant relink");
        var report = new Report();

        if (fromOrganizationId == toOrganizationId)
        {
            report.Ok($"Nothing to relink: source and target are both {toOrganizationId}");
            return report.ExitCode;
        }

        var result = await OwnerDatabase.RelinkTenantAsync(connections.Owner, fromOrganizationId, toOrganizationId);
        if (result is null)
            report.Fail($"No tenant is mapped to {fromOrganizationId} or to {toOrganizationId}: run register-tenant first.");
        else if (result.Value.Moved)
            report.Ok($"Tenant {result.Value.TenantId} re-pointed from {fromOrganizationId} to {toOrganizationId}");
        else
            report.Ok($"Tenant {result.Value.TenantId} already mapped to {toOrganizationId} (left unchanged)");

        return report.ExitCode;
    }

    /// <summary>
    /// Invites the first owner, pending until their first sign-in. Without it the
    /// tenant is fail-close for everybody, demo data or not.
    /// </summary>
    public static Task<int> InviteOwnerAsync(IServiceProvider services, OpsConnections connections, string organizationId, string email) =>
        InTenantAsync(services, connections, organizationId, "Owner", logger =>
            DemoSeeder.SeedMembershipsAsync(services, [new MembershipGrant(email, AppRole.Owner)], logger));

    /// <summary>
    /// Writes the demo dataset on the APPLICATION connection, inside the tenant's
    /// scope — so it goes through the stamp interceptor and the RLS policies exactly
    /// as the API's writes do, rather than around them. Idempotent (the seeders skip
    /// what already exists).
    /// </summary>
    public static Task<int> SeedDemoAsync(IServiceProvider services, OpsConnections connections, string organizationId) =>
        InTenantAsync(services, connections, organizationId, "Demo data", async logger =>
        {
            await DemoSeeder.SeedAsync(services, new DemoSeedOptions([]), logger);
            await BulkDemoSeeder.SeedAsync(services, logger);
        });

    /// <summary>Resolves the organization's tenant, or reports why it cannot.</summary>
    public static async Task<Guid?> FindTenantAsync(OpsConnections connections, string organizationId, Report report)
    {
        var tenantId = await OwnerDatabase.FindTenantAsync(connections.Owner, organizationId);
        if (tenantId is null)
            report.Fail($"No tenant is mapped to organization {organizationId}: run register-tenant first.");
        return tenantId;
    }

    private static async Task<int> InTenantAsync(
        IServiceProvider services,
        OpsConnections connections,
        string organizationId,
        string title,
        Func<ILogger, Task> work)
    {
        Report.Section(title);
        var report = new Report();

        var tenantId = await FindTenantAsync(connections, organizationId, report);
        if (tenantId is null) return report.ExitCode;

        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("TimeSloth.Ops");
        using (TenantScope.For(tenantId.Value))
            await work(logger);

        report.Ok($"Written to tenant {tenantId}");
        return report.ExitCode;
    }
}
