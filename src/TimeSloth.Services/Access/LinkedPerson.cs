using Microsoft.EntityFrameworkCore;
using TimeSloth.Persistence;

namespace TimeSloth.Services.Access;

internal static class LinkedPerson
{
    /// <summary>The planned person this user is, by their membership (ADR-0042), or null.</summary>
    public static Task<Guid?> ResourceIdOfUserAsync(this TimeSlothDbContext db, string userSub, CancellationToken ct) =>
        db.Memberships.AsNoTracking()
            .Where(m => m.UserSub == userSub)
            .Select(m => m.ResourceId)
            .FirstOrDefaultAsync(ct);
}
