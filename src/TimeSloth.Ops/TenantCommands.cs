using Microsoft.EntityFrameworkCore;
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
    /// <summary>Registers the tenant. Idempotent on its code.</summary>
    public static async Task<int> RegisterTenantAsync(OpsConnections connections, string code, string name)
    {
        Report.Section("Tenant");
        var report = new Report();

        var (tenantId, created) = await OwnerDatabase.EnsureTenantAsync(connections.Owner, code, name);
        report.Ok(created
            ? $"Registered tenant '{code}' ({tenantId}), named '{name}'"
            : $"Tenant '{code}' ({tenantId}) already registered (left unchanged)");

        return report.ExitCode;
    }

    /// <summary>
    /// Invites the first owner, pending until their first sign-in. Without it the
    /// tenant is fail-close for everybody, demo data or not.
    /// </summary>
    public static async Task<int> InviteOwnerAsync(IServiceProvider services, OpsConnections connections, string tenantCode, string email)
    {
        try
        {
            return await InTenantAsync(services, connections, tenantCode, "Owner", async logger =>
            {
                await CheckSeatAsync(services, connections, tenantCode, email);
                await DemoSeeder.SeedMembershipsAsync(services, [new MembershipGrant(email, AppRole.Owner)], logger);
            });
        }
        catch (TenantFullException ex)
        {
            var report = new Report();
            report.Fail(ex.Message);
            return report.ExitCode;
        }
        catch (DbUpdateException ex) when (ex.IsUniqueViolation())
        {
            // The seeder skips an address already in THIS tenant, so it is in another.
            var report = new Report();
            report.Fail($"{email} already belongs to another tenant: one person, one tenant (ADR-0040).");
            return report.ExitCode;
        }
    }

    private sealed class TenantFullException(string message) : Exception(message);

    /// <summary>The seat rule of ADR-0042. Whoever is already in takes no other seat: a re-run passes.</summary>
    private static async Task CheckSeatAsync(IServiceProvider services, OpsConnections connections, string tenantCode, string email)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TimeSlothDbContext>();
        if (await db.Memberships.AnyAsync(m => m.Email == email)) return;

        await using var control = OwnerDatabase.CreateControlPlaneContext(connections.Owner);
        var max = await control.Tenants.Where(t => t.Code == tenantCode).Select(t => t.MaxMembers).SingleAsync();
        var used = await db.Memberships.CountAsync();
        if (used >= max)
            throw new TenantFullException($"'{tenantCode}' has {used} of {max} seats taken: raise it with tenant.ps1 set-limit.");
    }

    /// <summary>
    /// Writes the demo dataset on the APPLICATION connection, inside the tenant's
    /// scope — so it goes through the stamp interceptor and the RLS policies exactly
    /// as the API's writes do, rather than around them. Idempotent (the seeders skip
    /// what already exists).
    /// </summary>
    public static Task<int> SeedDemoAsync(IServiceProvider services, OpsConnections connections, string tenantCode) =>
        InTenantAsync(services, connections, tenantCode, "Demo data", async logger =>
        {
            await DemoSeeder.SeedAsync(services, new DemoSeedOptions([]), logger);
            await BulkDemoSeeder.SeedAsync(services, logger);
        });

    /// <summary>The tenant with this code, or a report of why there is none.</summary>
    public static async Task<Guid?> FindTenantAsync(OpsConnections connections, string tenantCode, Report report)
    {
        var tenantId = await OwnerDatabase.FindTenantAsync(connections.Owner, tenantCode);
        if (tenantId is null)
            report.Fail($"No tenant has the code '{tenantCode}': run register-tenant first.");
        return tenantId;
    }

    private static async Task<int> InTenantAsync(
        IServiceProvider services,
        OpsConnections connections,
        string tenantCode,
        string title,
        Func<ILogger, Task> work)
    {
        Report.Section(title);
        var report = new Report();

        var tenantId = await FindTenantAsync(connections, tenantCode, report);
        if (tenantId is null) return report.ExitCode;

        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("TimeSloth.Ops");
        using (TenantScope.For(tenantId.Value))
            await work(logger);

        report.Ok($"Written to tenant {tenantId}");
        return report.ExitCode;
    }
}
