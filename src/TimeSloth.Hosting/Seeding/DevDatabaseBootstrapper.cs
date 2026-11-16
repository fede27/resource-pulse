using TimeSloth.Persistence;

namespace TimeSloth.Hosting.Seeding;

/// <summary>
/// Development-only database bring-up on the <b>owner</b> connection (ADR-0029).
/// </summary>
/// <remarks>
/// The owner-connection work itself lives in <see cref="OwnerDatabase"/>, shared with
/// <c>TimeSloth.Ops</c>, so the dev loop migrates through the same code a deploy
/// does. What stays here is what only Development has: the fake organization.
/// </remarks>
public static class DevDatabaseBootstrapper
{
    /// <summary>
    /// The organization id FakeAuth issues. It is a real row in the real
    /// registry — the fake path resolves its tenant through the same lookup the
    /// Zitadel path uses, so the fail-close logic is never bypassed in dev.
    /// </summary>
    public const string FakeOrganizationId = "dev-fake-org";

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
    /// Ensures the development tenant exists and returns its id. Idempotent: the
    /// organization id is the natural key, so a re-run reuses the same tenant.
    /// </summary>
    public static async Task<Guid> EnsureDevTenantAsync(string? ownerConnectionString, ILogger logger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerConnectionString);

        var (tenantId, created) = await OwnerDatabase.EnsureTenantAsync(
            ownerConnectionString, FakeOrganizationId, "Development");

        if (created) logger.LogInformation("Registered development tenant {TenantId}.", tenantId);
        return tenantId;
    }
}
