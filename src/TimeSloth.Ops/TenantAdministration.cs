using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TimeSloth.Common.Domain;
using TimeSloth.Common.Tenancy;
using TimeSloth.Domain.Access;
using TimeSloth.Domain.Tenancy;
using TimeSloth.Persistence;
using TimeSloth.Persistence.Outbox;
using TimeSloth.Persistence.Tenancy;

namespace TimeSloth.Ops;

/// <summary>
/// Day-to-day administration of the tenants and of who may enter them (ADR-0040),
/// driven by <c>deploy/tenants/tenant.ps1</c>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Every change is planned before it is made.</b> Without <c>--yes</c> a command
/// runs all its checks, says what it would do and stops with
/// <see cref="NeedsConfirmation"/>; with it, the same checks run again and the change
/// follows. One code path, so the preview cannot promise something else.
/// </para>
/// <para>
/// <b>The owner connection writes the registry and nothing else.</b> Everything about
/// people is read and written as the application role, one tenant at a time, under
/// row-level security: there is no query here that sees two tenants at once.
/// </para>
/// </remarks>
public sealed class TenantAdministration(IServiceProvider services, OpsConnections connections, bool confirmed)
{
    /// <summary>Exit code: the checks passed, nothing was written, <c>--yes</c> is missing.</summary>
    public const int NeedsConfirmation = 3;

    /// <summary>Twice the production cadence (24h): one late sweep is not news, two are.</summary>
    private static readonly TimeSpan SweepIsStale = TimeSpan.FromHours(48);

    private readonly Report _report = new();

    private sealed record TenantRow(Guid Id, string Code, string Name, TenantStatus Status, DateTime CreatedAt, int MaxMembers);

    private sealed record MemberRow(
        TenantRow Tenant, Guid Id, string Email, string? UserSub, string? DisplayName, AppRole Role,
        DateTime CreatedAt, DateTimeOffset? LastVisit, string? Mail, string? MailError);

    // ── Reading ──────────────────────────────────────────────────────────────

    public async Task<int> ListAsync()
    {
        await using var app = await Sql.OpenAsync(connections.Application);
        var tenants = await TenantsAsync(app);
        var rows = new List<string[]>();
        var notes = new List<string>();

        foreach (var tenant in tenants)
        {
            await EnterAsync(app, tenant.Id);
            var s = (await Sql.RowsAsync(app, """
                SELECT (SELECT count(*) FROM memberships WHERE user_sub IS NOT NULL),
                       (SELECT count(*) FROM memberships WHERE user_sub IS NULL),
                       (SELECT count(*) FROM memberships WHERE role = 'Owner'),
                       (SELECT count(*) FROM memberships WHERE role = 'Owner' AND user_sub IS NOT NULL),
                       (SELECT count(*) FROM resources WHERE is_active),
                       (SELECT count(*) FROM project_nodes WHERE parent_id IS NULL AND status = 'Active'),
                       (SELECT max(last_visited_at) FROM signal_visits),
                       (SELECT max(last_swept_at) FROM signal_sweep_states)
                """))[0];
            var (members, pending, owners, activeOwners) = ((long)s[0]!, (long)s[1]!, (long)s[2]!, (long)s[3]!);
            var lastSweep = (DateTime?)s[7];

            rows.Add([
                tenant.Code, tenant.Name, tenant.Status.ToString(), Day(tenant.CreatedAt),
                $"{members + pending}/{tenant.MaxMembers}", $"{pending}", $"{s[4]}", $"{s[5]}", Moment((DateTime?)s[6]), Moment(lastSweep),
                tenant.Id.ToString()
            ]);

            if (members + pending > tenant.MaxMembers)
                notes.Add($"{tenant.Code}: {members + pending} seats taken out of {tenant.MaxMembers}. Nobody is refused, but no invite can be made.");
            if (owners == 0) notes.Add($"{tenant.Code}: no Owner. Nobody can manage it: invite one.");
            else if (activeOwners == 0) notes.Add($"{tenant.Code}: no Owner has signed in yet.");
            if (tenant.Status == TenantStatus.Active)
            {
                if (lastSweep is null) notes.Add($"{tenant.Code}: never swept by the signal worker.");
                else if (DateTime.UtcNow - lastSweep > SweepIsStale)
                    notes.Add($"{tenant.Code}: the signal worker has not swept it since {Moment(lastSweep)}.");
            }
        }

        Table(["CODE", "NAME", "STATUS", "CREATED", "SEATS", "INVITED", "PEOPLE", "PROJECTS", "LAST VISIT", "LAST SWEEP", "ID"], rows);
        Console.WriteLine();
        foreach (var note in notes) _report.Warn(note);
        _report.Info($"{tenants.Count} tenant(s). A seat is a member or a pending invite. People and projects are the active ones; a visit is an opening of the dashboard.");
        return _report.ExitCode;
    }

    /// <summary>The members of one tenant, or of all of them when no code is given.</summary>
    public async Task<int> MembersAsync(string? tenantCode)
    {
        await using var app = await Sql.OpenAsync(connections.Application);
        var tenants = await TenantsAsync(app);
        if (tenantCode is not null)
        {
            if (Find(tenants, tenantCode) is not { } only) return _report.ExitCode;
            tenants = [only];
        }

        var members = new List<MemberRow>();
        foreach (var tenant in tenants) members.AddRange(await MembersOfAsync(app, tenant));

        Table(["TENANT", "EMAIL", "NAME", "ROLE", "STATE", "SINCE", "LAST VISIT", "INVITATION MAIL"],
            [.. members.Select(m => new[]
            {
                m.Tenant.Code, m.Email, m.DisplayName ?? "-", m.Role.ToString(),
                m.UserSub is null ? "invited" : "member", Day(m.CreatedAt), Moment(m.LastVisit?.UtcDateTime),
                m.UserSub is null ? m.Mail ?? "-" : "-"
            })]);
        Console.WriteLine();
        foreach (var m in members.Where(m => m.UserSub is null && m.MailError is not null))
            _report.Warn($"{m.Email}: the invitation has not left yet. {m.MailError}");
        _report.Info($"{members.Count(m => m.UserSub is not null)} member(s), {members.Count(m => m.UserSub is null)} invited and not signed in yet.");
        return _report.ExitCode;
    }

    // ── The tenant ───────────────────────────────────────────────────────────

    public async Task<int> CreateAsync(string code, string name, string? ownerEmail, int maxMembers)
    {
        await using var app = await Sql.OpenAsync(connections.Application);
        var tenants = await TenantsAsync(app);

        // The aggregates are the judges of what a code and an address look like.
        Tenant tenant;
        try
        {
            tenant = Tenant.Create(code, name, maxMembers);
            if (ownerEmail is not null) ownerEmail = Membership.Invite(ownerEmail, AppRole.Owner).Email;
        }
        catch (DomainException ex) { return Refuse(ex.Message); }

        if (tenants.FirstOrDefault(t => t.Code == code) is { } existing)
            return Refuse($"The code '{code}' is taken by '{existing.Name}'.");
        if (ownerEmail is not null && await PersonAsync(app, tenants, ownerEmail) is { } person)
            return Refuse($"{person.Email} already belongs to tenant '{person.Tenant.Code}': one person, one tenant. " +
                          "Create the tenant without them, then use move-member.");

        _report.Info($"Create tenant '{code}', named '{tenant.Name}', with {maxMembers} seat(s).");
        if (ownerEmail is null) _report.Warn("With no Owner nobody can enter it: invite one afterwards.");
        else _report.Info($"Invite {ownerEmail} as its Owner.");
        if (!confirmed) return NeedsConfirmation;

        await using (var control = OwnerDatabase.CreateControlPlaneContext(connections.Owner))
        {
            control.Tenants.Add(tenant);
            await control.SaveChangesAsync();
        }
        _report.Ok($"Tenant '{code}' created ({tenant.Id})");

        if (ownerEmail is not null) await InviteIntoAsync(tenant.Id, code, tenant.MaxMembers, ownerEmail, AppRole.Owner);
        return _report.ExitCode;
    }

    public async Task<int> SetStatusAsync(string code, TenantStatus target)
    {
        await using var app = await Sql.OpenAsync(connections.Application);
        if (Find(await TenantsAsync(app), code) is not { } tenant) return _report.ExitCode;
        if (tenant.Status == target)
        {
            _report.Ok($"'{tenant.Code}' is already {target}. Nothing to do.");
            return _report.ExitCode;
        }

        var members = (await MembersOfAsync(app, tenant)).Count(m => m.UserSub is not null);
        _report.Info($"'{tenant.Code}' ({tenant.Name}) goes from {tenant.Status} to {target}.");
        _report.Info(target == TenantStatus.Active
            ? $"Its {members} member(s) can enter again from their next request, and the signal worker resumes at its next sweep."
            : $"Its {members} member(s) are refused from their next request, and the signal worker skips it. No data is deleted.");
        if (!confirmed) return NeedsConfirmation;

        await using var control = OwnerDatabase.CreateControlPlaneContext(connections.Owner);
        var row = await control.Tenants.SingleAsync(t => t.Id == tenant.Id);
        if (target == TenantStatus.Active) row.Activate();
        else row.Suspend();
        await control.SaveChangesAsync();

        _report.Ok($"'{tenant.Code}' is {target}");
        return _report.ExitCode;
    }

    /// <summary>Changes how many people the tenant may hold. Nobody is ever removed by it.</summary>
    public async Task<int> SetLimitAsync(string code, int maxMembers)
    {
        await using var app = await Sql.OpenAsync(connections.Application);
        if (Find(await TenantsAsync(app), code) is not { } tenant) return _report.ExitCode;
        if (tenant.MaxMembers == maxMembers)
        {
            _report.Ok($"'{tenant.Code}' already has {maxMembers} seat(s). Nothing to do.");
            return _report.ExitCode;
        }
        if (maxMembers < 1) return Refuse("A tenant needs at least one seat, for its Owner.");

        var used = (await MembersOfAsync(app, tenant)).Count;
        _report.Info($"'{tenant.Code}' ({tenant.Name}) goes from {tenant.MaxMembers} to {maxMembers} seat(s); {used} taken, invites included.");
        if (used > maxMembers)
            _report.Warn($"Nobody is removed, but no invite can be made until {used - maxMembers + 1} seat(s) are freed.");
        if (!confirmed) return NeedsConfirmation;

        await using var control = OwnerDatabase.CreateControlPlaneContext(connections.Owner);
        (await control.Tenants.SingleAsync(t => t.Id == tenant.Id)).ChangeMaxMembers(maxMembers);
        await control.SaveChangesAsync();

        _report.Ok($"'{tenant.Code}' has {maxMembers} seat(s)");
        return _report.ExitCode;
    }

    // ── The people ───────────────────────────────────────────────────────────

    public async Task<int> InviteAsync(string code, string email, AppRole role)
    {
        await using var app = await Sql.OpenAsync(connections.Application);
        var tenants = await TenantsAsync(app);
        if (Find(tenants, code) is not { } tenant) return _report.ExitCode;

        try { email = Membership.Invite(email, role).Email; }
        catch (DomainException ex) { return Refuse(ex.Message); }

        if (await PersonAsync(app, tenants, email) is { } person)
            return Refuse(person.Tenant.Id == tenant.Id
                ? $"{person.Email} is already in '{tenant.Code}' as {person.Role}. To change the role use set-role."
                : $"{person.Email} already belongs to tenant '{person.Tenant.Code}': one person, one tenant. Use move-member.");

        if (await HasNoSeatAsync(app, tenant)) return _report.ExitCode;

        _report.Info($"Invite {email} to '{tenant.Code}' ({tenant.Name}) as {role}.");
        _report.Info("Whoever holds that address gets the role: check the spelling.");
        WarnIfNotActive(tenant);
        if (!confirmed) return NeedsConfirmation;

        await InviteIntoAsync(tenant.Id, tenant.Code, tenant.MaxMembers, email, role);
        return _report.ExitCode;
    }

    /// <summary>Has the invitation mailed again to somebody who has not signed in yet.</summary>
    public async Task<int> ResendInviteAsync(string email)
    {
        await using var app = await Sql.OpenAsync(connections.Application);
        if (await RequirePersonAsync(app, email) is not { } person) return _report.ExitCode;
        if (person.UserSub is not null)
            return Refuse($"{person.Email} has already signed in to '{person.Tenant.Code}': there is no invite to send.");

        _report.Info($"Mail {person.Email} the invitation to '{person.Tenant.Code}' ({person.Tenant.Name}) as {person.Role}.");
        WarnIfNotActive(person.Tenant);
        if (!confirmed) return NeedsConfirmation;

        await ResendAsync(person.Tenant.Id, m => m.Id == person.Id);
        return _report.ExitCode;
    }

    public async Task<int> SetRoleAsync(string email, AppRole role)
    {
        await using var app = await Sql.OpenAsync(connections.Application);
        if (await RequirePersonAsync(app, email) is not { } person) return _report.ExitCode;
        if (person.Role == role)
        {
            _report.Ok($"{person.Email} is already {role} in '{person.Tenant.Code}'. Nothing to do.");
            return _report.ExitCode;
        }
        if (await LeavesNoOwnerAsync(app, person)) return _report.ExitCode;

        _report.Info($"{Describe(person)} goes from {person.Role} to {role} in '{person.Tenant.Code}'.");
        if (!confirmed) return NeedsConfirmation;

        if (!await InTenantAsync(person.Tenant.Id, async db =>
            {
                if (await IsLastOwnerAsync(db, person)) return ChangedMeanwhile;
                (await db.Memberships.SingleAsync(m => m.Id == person.Id)).ChangeRole(role, OpsUserAccessor.SystemSub);
                return null;
            })) return _report.ExitCode;
        _report.Ok($"{person.Email} is {role} in '{person.Tenant.Code}', from their next request");
        return _report.ExitCode;
    }

    public async Task<int> RevokeAsync(string email)
    {
        await using var app = await Sql.OpenAsync(connections.Application);
        if (await RequirePersonAsync(app, email) is not { } person) return _report.ExitCode;
        if (await LeavesNoOwnerAsync(app, person)) return _report.ExitCode;

        _report.Info($"{Describe(person)} ({person.Role}) loses access to '{person.Tenant.Code}' from their next request.");
        _report.Info("Their account in Zitadel and the planning data stay.");
        if (!confirmed) return NeedsConfirmation;

        if (!await InTenantAsync(person.Tenant.Id, async db =>
            {
                if (await IsLastOwnerAsync(db, person)) return ChangedMeanwhile;
                db.Memberships.Remove(await db.Memberships.SingleAsync(m => m.Id == person.Id));
                return null;
            })) return _report.ExitCode;
        _report.Ok($"{person.Email} has no access any more");
        return _report.ExitCode;
    }

    /// <summary>
    /// Moves a person to another tenant: the membership is deleted here and created
    /// there, in one transaction. Never an update of <c>tenant_id</c>: a row does not
    /// migrate between tenants (ADR-0029).
    /// </summary>
    public async Task<int> MoveAsync(string email, string toCode, AppRole role)
    {
        await using var app = await Sql.OpenAsync(connections.Application);
        if (Find(await TenantsAsync(app), toCode) is not { } target) return _report.ExitCode;
        if (await RequirePersonAsync(app, email) is not { } person) return _report.ExitCode;
        if (person.Tenant.Id == target.Id)
            return Refuse($"{person.Email} is already in '{target.Code}'. To change the role use set-role.");
        if (await LeavesNoOwnerAsync(app, person)) return _report.ExitCode;
        if (await HasNoSeatAsync(app, target)) return _report.ExitCode;

        _report.Info($"{Describe(person)} leaves '{person.Tenant.Code}' ({person.Role}) and enters '{target.Code}' as {role}.");
        _report.Info($"Only the access moves: people, projects and coverage stay in '{person.Tenant.Code}'.");
        WarnIfNotActive(target);
        if (!confirmed) return NeedsConfirmation;

        // One connection crosses two tenants here, so the tenant is set per statement
        // and transaction-locally. Both writes still go through the ordinary policy.
        await using var transaction = await app.BeginTransactionAsync();
        await EnterAsync(app, person.Tenant.Id, local: true);
        await Sql.RowsAsync(app, MembershipSet.LockSql);
        if (await LeavesNoOwnerAsync(app, person, local: true)) return _report.ExitCode;
        var removed = await Sql.RowsAsync(app, "DELETE FROM memberships WHERE id = @id RETURNING id", ("id", person.Id));
        if (removed.Count != 1)
            return Refuse($"{person.Email} changed in the meantime. Nothing was written: try again.");

        // Always the old tenant first: two opposite moves at once are the one way these
        // locks could wait for each other, and Postgres ends that by refusing one.
        await EnterAsync(app, target.Id, local: true);
        await Sql.RowsAsync(app, MembershipSet.LockSql);
        if (await HasNoSeatAsync(app, target, local: true)) return _report.ExitCode;
        await Sql.RowsAsync(app, """
            INSERT INTO memberships (id, email, user_sub, display_name, role, granted_by_user_sub, created_at, tenant_id)
            VALUES (gen_random_uuid(), @email::citext, @sub, @name, @role, @by, now(), @tenant)
            RETURNING id
            """,
            ("email", person.Email), ("sub", (object?)person.UserSub ?? DBNull.Value), ("name", (object?)person.DisplayName ?? DBNull.Value),
            ("role", role.ToString()), ("by", OpsUserAccessor.SystemSub), ("tenant", target.Id));
        await transaction.CommitAsync();

        // Whoever has not signed in yet holds an invitation that names the old tenant.
        if (person.UserSub is null) await ResendAsync(target.Id, m => m.Email == person.Email);

        _report.Ok($"{person.Email} is {role} in '{target.Code}', from their next request");
        return _report.ExitCode;
    }

    // ── Shared ───────────────────────────────────────────────────────────────

    private int Refuse(string reason)
    {
        _report.Fail(reason);
        return _report.ExitCode;
    }

    private void WarnIfNotActive(TenantRow tenant)
    {
        if (tenant.Status != TenantStatus.Active)
            _report.Warn($"'{tenant.Code}' is {tenant.Status}: nobody can enter it, and no invitation leaves, until it is reactivated.");
    }

    private static string Describe(MemberRow person) =>
        person.UserSub is null ? $"{person.Email} (invited, never signed in)" : person.Email;

    private TenantRow? Find(List<TenantRow> tenants, string code)
    {
        var found = tenants.FirstOrDefault(t => string.Equals(t.Code, code, StringComparison.OrdinalIgnoreCase));
        if (found is null)
            _report.Fail($"No tenant has the code '{code}'. There are: {string.Join(", ", tenants.Select(t => t.Code))}.");
        return found;
    }

    private async Task<MemberRow?> RequirePersonAsync(NpgsqlConnection app, string email)
    {
        var person = await PersonAsync(app, await TenantsAsync(app), email);
        if (person is null) _report.Fail($"{email} is in no tenant.");
        return person;
    }

    /// <summary>Whether the tenant is full, invites included (ADR-0042); says so if it is.</summary>
    private async Task<bool> HasNoSeatAsync(NpgsqlConnection app, TenantRow tenant, bool local = false)
    {
        var used = (await MembersOfAsync(app, tenant, local: local)).Count;
        if (used < tenant.MaxMembers) return false;

        _report.Fail($"'{tenant.Code}' has {used} of {tenant.MaxMembers} seats taken, invites included: revoke somebody, or raise it with set-limit.");
        return true;
    }

    /// <summary>
    /// The rule of <c>MembershipService</c>, for the same reason: a tenant with no
    /// owner cannot give itself another. Waived for a tenant that is not active —
    /// moving its last people out is how one is wound down.
    /// </summary>
    private async Task<bool> LeavesNoOwnerAsync(NpgsqlConnection app, MemberRow person, bool local = false)
    {
        if (person.Role != AppRole.Owner || person.Tenant.Status != TenantStatus.Active) return false;
        if ((await MembersOfAsync(app, person.Tenant, local: local)).Count(m => m.Role == AppRole.Owner) > 1) return false;

        _report.Fail($"{person.Email} is the last Owner of '{person.Tenant.Code}': invite or promote another one first, or suspend the tenant.");
        return true;
    }

    private async Task InviteIntoAsync(Guid tenantId, string code, int maxMembers, string email, AppRole role)
    {
        if (!await InTenantAsync(tenantId, async db =>
            {
                if (await db.Memberships.CountAsync() >= maxMembers) return ChangedMeanwhile;
                db.Memberships.Add(Membership.Invite(email, role, OpsUserAccessor.SystemSub));
                return null;
            })) return;
        _report.Ok($"{email} is invited to '{code}' as {role}");
        SayMailIsOnItsWay();
    }

    private async Task ResendAsync(Guid tenantId, Expression<Func<Membership, bool>> who)
    {
        await InTenantAsync(tenantId, async db =>
        {
            (await db.Memberships.SingleAsync(who)).ResendInvite();
            return null;
        });
        SayMailIsOnItsWay();
    }

    /// <summary>It is the worker that sends it, from the event saved with the invite (ADR-0041).</summary>
    private void SayMailIsOnItsWay() =>
        _report.Info("The invitation is mailed by the worker, within a minute if the tenant is active: 'members' says when it has left.");

    private const string ChangedMeanwhile = "The members changed in the meantime. Nothing was written: try again.";

    private static async Task<bool> IsLastOwnerAsync(TimeSlothDbContext db, MemberRow person) =>
        person.Role == AppRole.Owner
        && person.Tenant.Status == TenantStatus.Active
        && await db.Memberships.CountAsync(m => m.Role == AppRole.Owner) <= 1;

    /// <summary>
    /// A write through the domain, the stamp interceptor and the policies, like the API's
    /// own, and alone among the changes to who is in the tenant. <paramref name="change"/>
    /// answers why it refuses, or null; the checks made for the preview are old by now.
    /// </summary>
    private async Task<bool> InTenantAsync(Guid tenantId, Func<TimeSlothDbContext, Task<string?>> change)
    {
        using var _ = TenantScope.For(tenantId);
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TimeSlothDbContext>();
        var refusal = await db.ChangeMembershipSetAsync(async () =>
        {
            var reason = await change(db);
            if (reason is null) await db.SaveChangesAsync();
            return reason;
        });
        if (refusal is not null) _report.Fail(refusal);
        return refusal is null;
    }

    private static async Task<List<TenantRow>> TenantsAsync(NpgsqlConnection app) =>
        [.. (await Sql.RowsAsync(app, "SELECT id, code::text, name, status, created_at, max_members FROM control_plane.tenants ORDER BY code"))
            .Select(r => new TenantRow((Guid)r[0]!, (string)r[1]!, (string)r[2]!, Enum.Parse<TenantStatus>((string)r[3]!), (DateTime)r[4]!, (int)r[5]!))];

    private static async Task<MemberRow?> PersonAsync(NpgsqlConnection app, List<TenantRow> tenants, string email)
    {
        foreach (var tenant in tenants)
            if ((await MembersOfAsync(app, tenant, email)).FirstOrDefault() is { } found) return found;
        return null;
    }

    private static async Task<List<MemberRow>> MembersOfAsync(
        NpgsqlConnection app, TenantRow tenant, string? email = null, bool local = false)
    {
        await EnterAsync(app, tenant.Id, local);
        var rows = await Sql.RowsAsync(app, """
            SELECT m.id, m.email::text, m.user_sub, m.display_name, m.role, m.created_at, v.last_visited_at,
                   o.status, o.completed_at, o.last_error
              FROM memberships m
              LEFT JOIN LATERAL (
                   SELECT status, completed_at, last_error FROM outbox_messages
                    WHERE type = @invited AND payload ->> 'membershipId' = m.id::text
                    ORDER BY occurred_at DESC LIMIT 1) o ON true
              LEFT JOIN signal_visits v ON v.user_sub = m.user_sub
             WHERE @email = '' OR m.email = @email::citext
             ORDER BY m.email
            """, ("email", email?.Trim() ?? string.Empty), ("invited", OutboxEvents.MembershipInvited));

        return [.. rows.Select(r => new MemberRow(
            tenant, (Guid)r[0]!, (string)r[1]!, (string?)r[2], (string?)r[3], Enum.Parse<AppRole>((string)r[4]!),
            (DateTime)r[5]!, (DateTime?)r[6],
            (string?)r[7] switch
            {
                nameof(OutboxStatus.Processed) => $"sent {Moment((DateTime?)r[8])}",
                nameof(OutboxStatus.Pending) => "waiting",
                nameof(OutboxStatus.Failed) => "FAILED",
                _ => null
            },
            (string?)r[9]))];
    }

    private static Task EnterAsync(NpgsqlConnection app, Guid tenantId, bool local = false) =>
        Sql.ScalarAsync<string>(app, "SELECT set_config('app.tenant_id', @tenant, @local)",
            ("tenant", tenantId.ToString()), ("local", local));

    private static string Day(DateTime utc) => utc.ToLocalTime().ToString("yyyy-MM-dd");

    private static string Moment(DateTime? utc) => utc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? "never";

    private static void Table(string[] header, List<string[]> rows)
    {
        var widths = header.Select((h, i) => rows.Select(r => r[i].Length).Append(h.Length).Max()).ToArray();
        Console.WriteLine();
        foreach (var row in rows.Prepend(header))
            Console.WriteLine("  " + string.Join("  ", row.Select((cell, i) => cell.PadRight(widths[i]))).TrimEnd());
    }
}
