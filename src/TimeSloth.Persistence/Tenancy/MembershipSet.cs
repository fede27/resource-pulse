using Microsoft.EntityFrameworkCore;

namespace TimeSloth.Persistence.Tenancy;

/// <summary>
/// Changes to WHO is in a tenant, one at a time (ADR-0042).
/// </summary>
/// <remarks>
/// "There is a free seat" and "an Owner remains" are statements about the set of
/// memberships, not about one row: two requests at once could each find them true and
/// together break them. The lock is per tenant and ends with the transaction.
/// </remarks>
public static class MembershipSet
{
    /// <summary>To be run inside a transaction, with <c>app.tenant_id</c> set.</summary>
    public const string LockSql =
        "SELECT pg_advisory_xact_lock(hashtextextended('memberships:' || current_setting('app.tenant_id'), 0))";

    /// <summary>
    /// Runs <paramref name="change"/> alone in this tenant, and commits what it saved. It
    /// must read what it decides on: it may run twice, if the connection drops.
    /// </summary>
    public static async Task<T> ChangeMembershipSetAsync<T>(
        this TimeSlothDbContext db, Func<Task<T>> change, CancellationToken ct = default)
    {
        // The in-memory provider of the tests has neither transactions nor a second writer.
        if (!db.Database.IsRelational()) return await change();

        // The hosts enable retries, and a retrying strategy refuses a transaction it
        // does not run itself.
        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(token);
            await db.Database.ExecuteSqlRawAsync(LockSql, token);
            var result = await change();
            await transaction.CommitAsync(token);
            return result;
        }, ct);
    }
}
