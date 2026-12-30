using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using TimeSloth.Domain.Access;
using TimeSloth.Domain.Tenancy;
using TimeSloth.Persistence.ControlPlane;

namespace TimeSloth.Persistence.Tenancy;

/// <summary>Where a person belongs: the tenant of their membership, and its status.</summary>
public sealed record MembershipLocation(Guid TenantId, TenantStatus Status);

/// <summary>The invite behind a link, for somebody who has not signed in yet (ADR-0042).</summary>
public sealed record InvitationLocation(
    string Organization, TenantStatus TenantStatus, string Email, AppRole Role, bool IsPending, DateTime ExpiresAt);

/// <summary>
/// Finds the tenant a person belongs to <b>before</b> any tenant is known, by reading
/// their own membership (ADR-0040). The only reader of <c>memberships</c> that runs
/// outside a tenant.
/// </summary>
public interface IMembershipLocator
{
    /// <summary>The tenant of the membership bound to this identity subject.</summary>
    Task<MembershipLocation?> FindBySubjectAsync(string userSub, CancellationToken ct = default);

    /// <summary>
    /// The tenant of the unclaimed invite sent to this address. The address must be
    /// one the identity provider has <b>verified</b>: whoever holds it gets the grant.
    /// </summary>
    Task<MembershipLocation?> FindPendingInviteAsync(string verifiedEmail, CancellationToken ct = default);

    /// <summary>
    /// The invite whose link carries the token with this hash, expired and accepted ones
    /// included. For showing it, never for entering a tenant.
    /// </summary>
    Task<InvitationLocation?> FindInvitationAsync(string tokenHash, CancellationToken ct = default);
}

/// <inheritdoc cref="IMembershipLocator"/>
/// <remarks>
/// <para>
/// It works through the <c>memberships_self_lookup</c> policy, which shows a session
/// the one row named by <c>app.lookup_sub</c>, <c>app.lookup_email</c> or
/// <c>app.lookup_invite</c>, for reading only. They are set <b>transaction-locally</b> and nowhere else: permissive policies
/// are OR-ed, so a lookup left on would add a row to ordinary reads of the table.
/// </para>
/// <para>
/// It runs on the control-plane context on purpose. That connection never carries a
/// tenant, and <see cref="TimeSlothDbContext"/>, whose filter and session depend on
/// one, stays out of it.
/// </para>
/// </remarks>
public sealed class MembershipLocator(ControlPlaneDbContext controlPlane) : IMembershipLocator
{
    public const string SubjectVariable = "app.lookup_sub";
    public const string EmailVariable = "app.lookup_email";
    public const string InviteVariable = "app.lookup_invite";

    public Task<MembershipLocation?> FindBySubjectAsync(string userSub, CancellationToken ct = default) =>
        FindAsync(SubjectVariable, userSub, "m.user_sub = @value", "m.tenant_id, t.status", ReadLocation, ct);

    public Task<MembershipLocation?> FindPendingInviteAsync(string verifiedEmail, CancellationToken ct = default) =>
        FindAsync(EmailVariable, verifiedEmail, "m.user_sub IS NULL AND m.email = @value::citext", "m.tenant_id, t.status", ReadLocation, ct);

    public Task<InvitationLocation?> FindInvitationAsync(string tokenHash, CancellationToken ct = default) =>
        FindAsync(InviteVariable, tokenHash, "m.invite_token_hash = @value",
            "t.name, t.status, m.email::text, m.role, m.user_sub IS NULL, m.invite_token_expires_at",
            r => new InvitationLocation(
                r.GetString(0), Enum.Parse<TenantStatus>(r.GetString(1)), r.GetString(2),
                Enum.Parse<AppRole>(r.GetString(3)), r.GetBoolean(4), r.GetDateTime(5)),
            ct);

    private static MembershipLocation ReadLocation(NpgsqlDataReader r) =>
        new(r.GetGuid(0), Enum.Parse<TenantStatus>(r.GetString(1)));

    private async Task<T?> FindAsync<T>(
        string variable, string value, string predicate, string columns, Func<NpgsqlDataReader, T> read, CancellationToken ct)
        where T : class
    {
        // An empty setting matches nothing in the policy; do not even ask.
        if (string.IsNullOrWhiteSpace(value)) return null;

        // The hosts enable retries, and a retrying strategy refuses a transaction it
        // does not run itself.
        var strategy = controlPlane.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async token =>
        {
            await using var transaction = await controlPlane.Database.BeginTransactionAsync(token);
            var connection = (NpgsqlConnection)controlPlane.Database.GetDbConnection();

            await using var batch = new NpgsqlBatch(connection, (NpgsqlTransaction)transaction.GetDbTransaction())
            {
                BatchCommands =
                {
                    new NpgsqlBatchCommand("SELECT set_config(@name, @value, true)")
                    {
                        Parameters = { new("name", variable), new("value", value) }
                    },
                    // The predicate repeats the policy: under a role the policies do not
                    // constrain, this must still be one person's row and not the first.
                    new NpgsqlBatchCommand($"""
                        SELECT {columns}
                          FROM public.memberships m
                          JOIN control_plane.tenants t ON t.id = m.tenant_id
                         WHERE {predicate}
                        """)
                    {
                        Parameters = { new("value", value) }
                    }
                }
            };

            T? found = null;
            await using (var reader = await batch.ExecuteReaderAsync(token))
            {
                await reader.NextResultAsync(token);
                if (await reader.ReadAsync(token)) found = read(reader);
            }

            await transaction.CommitAsync(token);
            return found;
        }, ct);
    }
}
