using TimeSloth.Persistence;

namespace TimeSloth.Hosting.Seeding;

/// <summary>
/// Development-only database bring-up on the <b>owner</b> connection (ADR-0029).
/// </summary>
/// <remarks>
/// The owner-connection work itself lives in <see cref="OwnerDatabase"/>, shared with
/// <c>TimeSloth.Ops</c>, so the dev loop migrates through the same code a deploy
/// does. What stays here is what only Development has: its own tenant.
/// </remarks>
public static class DevDatabaseBootstrapper
{
    /// <summary>
    /// The development tenant. A real row in the real registry, reached through real
    /// memberships by both FakeAuth and Zitadel users, so the fail-close logic is never
    /// bypassed in dev.
    /// </summary>
    private const string DevTenantCode = "development";

    public static async Task MigrateAsync(string? ownerConnectionString, ILogger logger)
    {
        if (string.IsNullOrWhiteSpace(ownerConnectionString))
        {
            logger.LogWarning("No owner connection string available; skipping migrations.");
            return;
        }

        await OwnerDatabase.MigrateAsync(ownerConnectionString);

        logger.LogInformation("Database migrations applied (control plane + domain).");
    }

    /// <summary>
    /// Ensures the development tenant exists and returns its id. Idempotent by code.
    /// </summary>
    public static async Task<Guid> EnsureDevTenantAsync(string? ownerConnectionString, ILogger logger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerConnectionString);

        var (tenantId, created) = await OwnerDatabase.EnsureTenantAsync(
            ownerConnectionString, DevTenantCode, "Development");

        if (created) logger.LogInformation("Registered development tenant {TenantId}.", tenantId);
        return tenantId;
    }
}
