using System.Security.Claims;
using TimeSloth.Common.Tenancy;
using TimeSloth.Domain.Access;
using TimeSloth.Hosting.Seeding;
using TimeSloth.Persistence;
using TimeSloth.Seeding;

namespace TimeSloth.Hosting.Setup;

/// <summary>
/// Migrations and seeding on Development startup. Anywhere else nothing here runs:
/// a deployed database is migrated and seeded by <c>TimeSloth.Ops</c>, through the
/// same <see cref="OwnerDatabase"/> and the same seeders.
/// </summary>
public static class DevBootstrapSetup
{
    /// <summary>The FakeAuth subject when configuration does not override it.</summary>
    private const string DevUserSub = "dev-user-001";

    public static async Task RunTimeSlothDevBootstrapAsync(this WebApplication app)
    {
        if (!app.Environment.IsDevelopment()) return;

        var connections = app.Services.GetRequiredService<DatabaseConnections>();

        // DDL runs on the OWNER connection: the application role deliberately has no
        // rights to create tables or alter policies. Seeding below stays on the
        // application connection, so it exercises the isolation rather than
        // sidestepping it.
        await DevDatabaseBootstrapper.MigrateAsync(connections.Owner, app.Logger);

        // Everything below is tenant data, so it needs a tenant. Development gets a
        // deterministic one, registered in the control plane against the fake
        // organization FakeAuth issues — so even the fake path resolves its tenant
        // through the real registry rather than bypassing it.
        var devTenantId = await DevDatabaseBootstrapper.EnsureDevTenantAsync(
            connections.Owner, app.Logger);

        var options = new DemoSeedOptions(DevMemberships(app.Configuration), LinkedUserSub: DevUserSub);

        using (TenantScope.For(devTenantId))
        {
            await AsSeedUserAsync(app, "seeder", "Dev Seeder",
                () => DemoSeeder.SeedAsync(app.Services, options, app.Logger));
            await AsSeedUserAsync(app, "bulk-seeder", "Bulk Dev Seeder",
                () => BulkDemoSeeder.SeedAsync(app.Services, app.Logger));
        }
    }

    /// <summary>
    /// The Development identities as owners (ADR-0030). The two providers need
    /// different treatment: FakeAuth's subject is configuration, so its grant is
    /// created already claimed; Zitadel's is minted at first login, so the admin
    /// gets a pending invite keyed by email. Without the latter, the very first real
    /// login on the Zitadel path would be a 403 with no way out.
    /// </summary>
    private static List<MembershipGrant> DevMemberships(IConfiguration configuration)
    {
        var fakeSub = configuration["FakeAuth:Sub"] ?? DevUserSub;
        var fakeEmail = configuration["FakeAuth:Email"] ?? "dev@timesloth.local";

        // Matches ZITADEL_FIRSTINSTANCE_ORG_HUMAN_EMAIL_ADDRESS in the AppHost.
        var zitadelAdminEmail = configuration["Zitadel:AdminEmail"] ?? "admin@timesloth.local";

        var grants = new List<MembershipGrant> { new(fakeEmail, AppRole.Owner, fakeSub, "Dev User") };
        if (!string.Equals(zitadelAdminEmail, fakeEmail, StringComparison.OrdinalIgnoreCase))
            grants.Add(new MembershipGrant(zitadelAdminEmail, AppRole.Owner));
        return grants;
    }

    /// <summary>
    /// Runs a seeding pass with a named author. The API's AuditInterceptor reads the
    /// user from the HTTP context, which is empty outside a request — so a fake one
    /// is pinned for the duration, and the rows are stamped with a machine name
    /// rather than left blank.
    /// </summary>
    private static async Task AsSeedUserAsync(WebApplication app, string sub, string name, Func<Task> seed)
    {
        var httpContextAccessor = app.Services.GetRequiredService<IHttpContextAccessor>();
        httpContextAccessor.HttpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, sub),
                new Claim(ClaimTypes.Name, name)
            ], "Seed"))
        };

        try
        {
            await seed();
        }
        finally
        {
            httpContextAccessor.HttpContext = null;
        }
    }
}
