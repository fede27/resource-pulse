using Microsoft.EntityFrameworkCore;
using Npgsql;
using TimeSloth.Persistence;
using TimeSloth.Persistence.Tenancy;

namespace TimeSloth.Ops;

/// <summary>
/// The commands that work on the schema and on privileges: what a deploy must
/// establish before any tenant data exists, and must prove afterwards.
/// </summary>
/// <remarks>
/// The checks exist because a managed Postgres decides what its users can do, and
/// does not document all of it. The isolation of ADR-0029 rests on the application
/// role being NOSUPERUSER NOBYPASSRLS and owning nothing — so that is verified on
/// the real instance, never assumed from how the role was created.
/// </remarks>
public static class DatabaseCommands
{
    private const int MinimumServerVersion = 150000; // NULLS NOT DISTINCT (ux_plan_signals_live_identity)

    private static readonly string[] RequiredExtensions = ["citext", "btree_gist"];

    // ── preflight ───────────────────────────────────────────────────────────

    public static async Task<int> PreflightAsync(OpsConnections connections, bool allowPlaintext)
    {
        var report = new Report();

        Report.Section($"Owner connection ({connections.OwnerRole})");
        var owner = await TryOpenAsync(connections.Owner, connections.OwnerRole, report);
        if (owner is null) return report.ExitCode;

        await using (owner)
        {
            var versionNum = int.Parse(await Sql.ScalarAsync<string>(owner, "SELECT current_setting('server_version_num')"));
            var version = await Sql.ScalarAsync<string>(owner, "SELECT current_setting('server_version')");
            report.Check(versionNum >= MinimumServerVersion,
                $"PostgreSQL {version}",
                $"PostgreSQL {version}: 15 or later is required (NULLS NOT DISTINCT).");

            await CheckTlsAsync(owner, allowPlaintext, report);

            report.Info($"Database {await Sql.ScalarAsync<string>(owner, "SELECT current_database()")}");

            var ownerAttributes = (await Sql.RowsAsync(owner,
                "SELECT rolsuper, rolbypassrls FROM pg_roles WHERE rolname = current_user"))[0];
            if ((bool)ownerAttributes[0]!)
                report.Warn("The owner is a SUPERUSER. Unexpected on a managed instance; the isolation is still enforced on the application role.");
            else
                report.Ok($"Owner is not a superuser (bypassrls={ownerAttributes[1]})");

            report.Check(await Sql.ScalarAsync<bool>(owner, "SELECT has_database_privilege(current_database(), 'CREATE')"),
                "Owner can CREATE in the database (control_plane schema, extensions)",
                "Owner has no CREATE on the database: grant the 'All' permission on it to the owner user.");
            report.Check(await Sql.ScalarAsync<bool>(owner, "SELECT has_schema_privilege('public', 'CREATE')"),
                "Owner can CREATE in schema public",
                "Owner has no CREATE on schema public: grant the 'All' permission on the database to the owner user.");

            var available = (await Sql.RowsAsync(owner,
                    "SELECT name FROM pg_available_extensions WHERE name = ANY(@names)",
                    ("names", RequiredExtensions)))
                .Select(row => (string)row[0]!)
                .ToHashSet();
            foreach (var extension in RequiredExtensions)
                report.Check(available.Contains(extension),
                    $"Extension {extension} available",
                    $"Extension {extension} is not available on this instance.");

            Report.Section($"Application role ({connections.AppRole})");
            await CheckApplicationRoleAsync(owner, connections, report);

            Report.Section("State");
            await ReportMigrationStateAsync(owner, report);
            report.Info($"max_connections = {await Sql.ScalarAsync<string>(owner, "SELECT current_setting('max_connections')")}, " +
                        $"open now = {await Sql.ScalarAsync<long>(owner, "SELECT count(*) FROM pg_stat_activity")}");
        }

        Report.Section($"Application connection ({connections.AppRole})");
        var app = await TryOpenAsync(connections.Application, connections.AppRole, report);
        if (app is not null)
            await using (app)
            {
                var user = await Sql.ScalarAsync<string>(app, "SELECT current_user");
                report.Check(user == connections.AppRole, $"Signed in as {user}", $"Signed in as {user}, expected {connections.AppRole}.");
                await CheckTlsAsync(app, allowPlaintext, report);
            }

        return report.ExitCode;
    }

    private static async Task CheckApplicationRoleAsync(NpgsqlConnection owner, OpsConnections connections, Report report)
    {
        var rows = await Sql.RowsAsync(owner,
            "SELECT rolsuper, rolbypassrls, rolcanlogin FROM pg_roles WHERE rolname = @role",
            ("role", connections.AppRole));
        if (rows.Count == 0)
        {
            report.Fail($"Role {connections.AppRole} does not exist: create the user on the instance first.");
            return;
        }

        var (super, bypass, login) = ((bool)rows[0][0]!, (bool)rows[0][1]!, (bool)rows[0][2]!);
        report.Check(!super, "Not a superuser", "The application role is a SUPERUSER: every RLS policy would be inert.");
        report.Check(!bypass, "NOBYPASSRLS", "The application role has BYPASSRLS: every RLS policy would be inert.");
        report.Check(login, "Can log in", "The application role cannot log in.");

        // Attributes are not inherited, but SET ROLE switches to them: a member of a
        // privileged role, or of the owner (who can ALTER TABLE ... DISABLE ROW
        // LEVEL SECURITY), is only one statement away from every tenant.
        var reachable = await Sql.RowsAsync(owner, """
            SELECT r.rolname, r.rolsuper, r.rolbypassrls
              FROM pg_roles r
             WHERE r.rolname <> @app
               AND pg_has_role(@app::name, r.oid, 'MEMBER')
            """, ("app", connections.AppRole));
        foreach (var row in reachable)
        {
            var name = (string)row[0]!;
            if ((bool)row[1]! || (bool)row[2]! || name == connections.OwnerRole)
                report.Fail($"The application role is a member of {name}, which can bypass row-level security.");
            else
                report.Info($"Member of {name}");
        }
        if (!reachable.Any(row => (bool)row[1]! || (bool)row[2]! || (string)row[0]! == connections.OwnerRole))
            report.Ok("No membership leads to a role that bypasses row-level security");
    }

    // ── grant ───────────────────────────────────────────────────────────────

    /// <summary>
    /// The application role's privileges, idempotent, safe before and after the
    /// migrations: default privileges for what the owner creates from now on, plus
    /// the same grants on whatever already exists. DML only — never TRUNCATE, which
    /// row-level security does not filter, and never DDL.
    /// </summary>
    public static async Task<int> GrantAsync(OpsConnections connections)
    {
        var report = new Report();
        Report.Section($"Grants to {connections.AppRole}");

        await using var owner = await Sql.OpenAsync(connections.Owner);
        await ApplyGrantsAsync(owner, connections.AppRole);
        report.Ok("Schema public: USAGE; tables: SELECT, INSERT, UPDATE, DELETE; sequences: USAGE, SELECT (existing and default)");

        if (await ControlPlaneExistsAsync(owner))
            report.Ok("control_plane: USAGE; tenants: SELECT only");

        report.Check(await Sql.ScalarAsync<bool>(owner, "SELECT has_schema_privilege(@app::name, 'public', 'USAGE')", ("app", connections.AppRole)),
            "USAGE on schema public is effective",
            "USAGE on schema public is not effective for the application role.");
        return report.ExitCode;
    }

    private static async Task ApplyGrantsAsync(NpgsqlConnection owner, string app)
    {
        await Sql.ExecuteAsync(owner, $"""
            GRANT USAGE ON SCHEMA public TO {app};
            ALTER DEFAULT PRIVILEGES IN SCHEMA public GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO {app};
            ALTER DEFAULT PRIVILEGES IN SCHEMA public GRANT USAGE, SELECT ON SEQUENCES TO {app};
            GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA public TO {app};
            GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA public TO {app};
            """);

        // The registry is READ-ONLY to the application role (ADR-0029). The
        // control-plane migration grants the same, but only to a role literally
        // named timesloth_app; this does it for whichever role is configured.
        if (await ControlPlaneExistsAsync(owner))
            await Sql.ExecuteAsync(owner, $"""
                GRANT USAGE ON SCHEMA control_plane TO {app};
                GRANT SELECT ON control_plane.tenants TO {app};
                """);
    }

    private static async Task<bool> ControlPlaneExistsAsync(NpgsqlConnection connection) =>
        await Sql.ScalarAsync<bool>(connection, "SELECT to_regclass('control_plane.tenants') IS NOT NULL");

    // ── migrate ─────────────────────────────────────────────────────────────

    public static async Task<int> MigrateAsync(OpsConnections connections)
    {
        var report = new Report();
        Report.Section("Migrations");

        await using (var control = OwnerDatabase.CreateControlPlaneContext(connections.Owner))
            report.Info($"Control plane: {(await control.Database.GetPendingMigrationsAsync()).Count()} pending");
        await using (var domain = OwnerDatabase.CreateDomainContext(connections.Owner))
            report.Info($"Domain: {(await domain.Database.GetPendingMigrationsAsync()).Count()} pending");

        await OwnerDatabase.MigrateAsync(connections.Owner);
        report.Ok("Control plane and domain are up to date");

        // Default privileges only cover objects created after they were set; this
        // also covers a database whose grant step ran late, or not at all.
        await using var owner = await Sql.OpenAsync(connections.Owner);
        await ApplyGrantsAsync(owner, connections.AppRole);
        report.Ok($"Grants to {connections.AppRole} re-applied");

        return report.ExitCode;
    }

    // ── verify ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Read-only proof of the isolation model on the real instance: every tenant
    /// table under ENABLE + FORCE with a USING and a WITH CHECK policy, and an
    /// application role that can do DML on them and nothing more.
    /// </summary>
    public static async Task<int> VerifyAsync(OpsConnections connections)
    {
        var report = new Report();
        await using var owner = await Sql.OpenAsync(connections.Owner);
        var app = ("app", (object)connections.AppRole);

        Report.Section("Row-level security on tenant tables");
        var tables = await Sql.RowsAsync(owner, """
            SELECT c.relname,
                   c.relrowsecurity,
                   c.relforcerowsecurity,
                   (SELECT count(*) FROM pg_policy p
                     WHERE p.polrelid = c.oid AND p.polqual IS NOT NULL AND p.polwithcheck IS NOT NULL),
                   pg_get_userbyid(c.relowner),
                   has_table_privilege(@app::name, c.oid, 'SELECT'),
                   has_table_privilege(@app::name, c.oid, 'INSERT'),
                   has_table_privilege(@app::name, c.oid, 'UPDATE'),
                   has_table_privilege(@app::name, c.oid, 'DELETE'),
                   has_table_privilege(@app::name, c.oid, 'TRUNCATE'),
                   has_table_privilege(@app::name, c.oid, 'TRIGGER'),
                   (SELECT count(*) FROM pg_policy p WHERE p.polrelid = c.oid)
              FROM pg_class c
              JOIN pg_namespace n ON n.oid = c.relnamespace
             WHERE n.nspname = 'public'
               AND c.relkind IN ('r', 'p')
               AND EXISTS (SELECT 1 FROM pg_attribute a
                            WHERE a.attrelid = c.oid AND a.attname = 'tenant_id' AND NOT a.attisdropped)
             ORDER BY c.relname
            """, app);

        if (tables.Count == 0) report.Fail("No tenant table found: have the migrations run?");

        var clean = 0;
        foreach (var row in tables)
        {
            var name = (string)row[0]!;
            var problems = new List<string>();
            if (!(bool)row[1]!) problems.Add("RLS not enabled");
            if (!(bool)row[2]!) problems.Add("RLS not forced");
            if ((long)row[3]! == 0) problems.Add("no policy with both USING and WITH CHECK");
            if ((string)row[4]! == connections.AppRole) problems.Add("owned by the application role");
            if (!(bool)row[5]! || !(bool)row[6]! || !(bool)row[7]! || !(bool)row[8]!) problems.Add("application role lacks DML");
            if ((bool)row[9]!) problems.Add("application role can TRUNCATE, which RLS does not filter");

            // Permissive policies are OR-ed: one more can only show more rows. The
            // self-lookup on memberships is the single sanctioned one (ADR-0040).
            var allowed = name == "memberships" ? 2 : 1;
            if ((long)row[11]! != allowed) problems.Add($"{row[11]} policies instead of {allowed}");

            if (problems.Count > 0) report.Fail($"{name}: {string.Join("; ", problems)}");
            else clean++;

            if ((bool)row[10]!) report.Warn($"{name}: application role holds TRIGGER");
        }
        if (tables.Count > 0 && clean == tables.Count)
            report.Ok($"{tables.Count} tenant tables: ENABLE + FORCE, USING + WITH CHECK, DML only for {connections.AppRole}");

        report.Check(await Sql.ScalarAsync<bool>(owner, """
                SELECT EXISTS (
                    SELECT 1
                      FROM pg_policy p
                     WHERE p.polrelid = to_regclass('public.memberships')
                       AND p.polname = 'memberships_self_lookup'
                       AND p.polcmd = 'r'
                       AND pg_get_expr(p.polqual, p.polrelid) LIKE '%app.lookup_sub%'
                       AND pg_get_expr(p.polqual, p.polrelid) LIKE '%app.lookup_email%'
                       AND pg_get_expr(p.polqual, p.polrelid) LIKE '%app.lookup_invite%')
                """),
            "memberships: the self-lookup policy is there, for SELECT only",
            "memberships: the self-lookup policy is missing or not SELECT-only: nobody could be led to their tenant, or a lookup could write.");

        var outside = await Sql.RowsAsync(owner, """
            SELECT c.relname
              FROM pg_class c
              JOIN pg_namespace n ON n.oid = c.relnamespace
             WHERE n.nspname = 'public'
               AND c.relkind IN ('r', 'p')
               AND c.relname <> '__EFMigrationsHistory'
               AND NOT EXISTS (SELECT 1 FROM pg_attribute a
                                WHERE a.attrelid = c.oid AND a.attname = 'tenant_id' AND NOT a.attisdropped)
            """);
        foreach (var row in outside)
            report.Warn($"{row[0]}: a table in public without tenant_id, outside row-level security");

        var sequences = await Sql.RowsAsync(owner, """
            SELECT c.relname
              FROM pg_class c
              JOIN pg_namespace n ON n.oid = c.relnamespace
             WHERE n.nspname = 'public' AND c.relkind = 'S'
               -- The planner may evaluate predicates in any order, and the function
               -- raises on anything that is not a sequence: CASE pins the order.
               AND CASE WHEN c.relkind = 'S'
                        THEN NOT has_sequence_privilege(@app::name, c.oid, 'USAGE')
                        ELSE false END
            """, app);
        foreach (var row in sequences)
            report.Fail($"Sequence {row[0]}: application role lacks USAGE");

        Report.Section("Control plane");
        if (!await ControlPlaneExistsAsync(owner))
        {
            report.Fail("control_plane.tenants does not exist: have the migrations run?");
        }
        else
        {
            report.Check(await Sql.ScalarAsync<bool>(owner, "SELECT has_table_privilege(@app::name, 'control_plane.tenants', 'SELECT')", app),
                "Application role can read the tenant registry",
                "Application role cannot read control_plane.tenants: no request could resolve a tenant.");
            var writes = await Sql.ScalarAsync<bool>(owner, """
                SELECT has_table_privilege(@app::name, 'control_plane.tenants', 'INSERT')
                    OR has_table_privilege(@app::name, 'control_plane.tenants', 'UPDATE')
                    OR has_table_privilege(@app::name, 'control_plane.tenants', 'DELETE')
                    OR has_table_privilege(@app::name, 'control_plane.tenants', 'TRUNCATE')
                """, app);
            report.Check(!writes,
                "Application role cannot write the tenant registry",
                "Application role can WRITE control_plane.tenants: a request could reactivate or alter a tenant.");
        }

        Report.Section("DDL");
        // Not an isolation breach — a table the application role created would not
        // be a tenant table — but the role is meant to have no DDL at all.
        if (await Sql.ScalarAsync<bool>(owner, "SELECT has_schema_privilege(@app::name, 'public', 'CREATE')", app))
            report.Warn("Application role can CREATE in schema public");
        else
            report.Ok("Application role cannot CREATE in schema public");
        if (await Sql.ScalarAsync<bool>(owner, "SELECT has_database_privilege(@app::name, current_database(), 'CREATE')", app))
            report.Warn("Application role can CREATE schemas in the database");
        else
            report.Ok("Application role cannot CREATE schemas in the database");

        Report.Section("State");
        await ReportMigrationStateAsync(owner, report);
        var extensions = (await Sql.RowsAsync(owner, "SELECT extname FROM pg_extension ORDER BY 1")).Select(row => (string)row[0]!);
        report.Info($"Extensions: {string.Join(", ", extensions)}");

        return report.ExitCode;
    }

    // ── smoke ───────────────────────────────────────────────────────────────

    /// <summary>
    /// The isolation seen from the application role itself: nothing without a
    /// tenant, nothing under a stranger's tenant, the data under its own.
    /// </summary>
    public static async Task<int> SmokeAsync(OpsConnections connections, Guid tenantId, bool expectDemoData)
    {
        var report = new Report();
        Report.Section($"As {connections.AppRole}");
        await using var app = await Sql.OpenAsync(connections.Application);

        report.Check(await Sql.ScalarAsync<long>(app, "SELECT count(*) FROM control_plane.tenants") > 0,
            "Reads the tenant registry",
            "The tenant registry looks empty to the application role.");

        report.Check(await Sql.ScalarAsync<long>(app, "SELECT count(*) FROM resources") == 0,
            "No tenant set: 0 rows",
            "With NO tenant set the application role sees rows: isolation is broken.");

        await SetTenantAsync(app, Guid.NewGuid());
        report.Check(await Sql.ScalarAsync<long>(app, "SELECT count(*) FROM resources") == 0,
            "Unknown tenant set: 0 rows",
            "Under an unknown tenant the application role sees rows: isolation is broken.");

        await SetTenantAsync(app, tenantId);
        var memberships = await Sql.ScalarAsync<long>(app, "SELECT count(*) FROM memberships");
        report.Check(memberships > 0,
            $"Tenant {tenantId}: {memberships} membership(s)",
            $"Tenant {tenantId} has no membership: nobody can sign in to it (fail-close).");

        await CheckLookupAsync(connections, app, tenantId, report);

        var counts = (await Sql.RowsAsync(app, """
            SELECT (SELECT count(*) FROM resources),
                   (SELECT count(*) FROM project_nodes WHERE parent_id IS NULL),
                   (SELECT count(*) FROM demands),
                   (SELECT count(*) FROM allocations)
            """))[0];
        var line = $"{counts[0]} people, {counts[1]} projects, {counts[2]} demands, {counts[3]} coverages";
        if (expectDemoData) report.Check((long)counts[0]! > 0, line, $"No demo data under tenant {tenantId}.");
        else report.Info(line);

        return report.ExitCode;
    }

    /// <summary>
    /// The step before any tenant is known (ADR-0040), through the very code the API
    /// runs: a person of this tenant is led to it, a stranger to none.
    /// </summary>
    private static async Task CheckLookupAsync(OpsConnections connections, NpgsqlConnection app, Guid tenantId, Report report)
    {
        await using var control = OwnerDatabase.CreateControlPlaneContext(connections.Application);
        var locator = new MembershipLocator(control);

        var people = await Sql.RowsAsync(app, "SELECT email::text, user_sub FROM memberships ORDER BY user_sub NULLS LAST");
        var led = 0;
        foreach (var person in people)
        {
            var found = person[1] is string sub
                ? await locator.FindBySubjectAsync(sub)
                : await locator.FindPendingInviteAsync((string)person[0]!);
            if (found?.TenantId == tenantId) led++;
        }
        report.Check(led == people.Count,
            $"Every membership leads its holder to the tenant ({led})",
            $"Only {led} of {people.Count} memberships lead their holder to the tenant: the others could not sign in.");

        var stranger = Guid.NewGuid().ToString("N");
        report.Check(
            await locator.FindBySubjectAsync(stranger) is null
            && await locator.FindPendingInviteAsync($"{stranger}@example.invalid") is null,
            "A stranger is led to no tenant",
            "A stranger was led to a tenant: the self-lookup shows somebody else's membership.");
    }

    private static Task SetTenantAsync(NpgsqlConnection connection, Guid tenantId) =>
        Sql.ScalarAsync<string>(connection, "SELECT set_config('app.tenant_id', @tenant, false)",
            ("tenant", tenantId.ToString()));

    // ── shared ──────────────────────────────────────────────────────────────

    private static async Task<NpgsqlConnection?> TryOpenAsync(string connectionString, string role, Report report)
    {
        try
        {
            var connection = await Sql.OpenAsync(connectionString);
            report.Ok($"Connected as {role}");
            return connection;
        }
        catch (Exception ex)
        {
            report.Fail($"Cannot connect as {role}: {Describe(ex)}");
            return null;
        }
    }

    private static string Describe(Exception ex) =>
        ex.InnerException is null ? ex.Message : $"{ex.Message} ({Describe(ex.InnerException)})";

    private static async Task CheckTlsAsync(NpgsqlConnection connection, bool allowPlaintext, Report report)
    {
        var ssl = await Sql.ScalarAsync<bool>(connection,
            "SELECT coalesce((SELECT ssl FROM pg_stat_ssl WHERE pid = pg_backend_pid()), false)");
        if (ssl) report.Ok("TLS");
        else if (allowPlaintext) report.Warn("No TLS (allowed for a local rehearsal only)");
        else report.Fail("The connection is not encrypted.");
    }

    private static async Task ReportMigrationStateAsync(NpgsqlConnection owner, Report report)
    {
        var control = await CountMigrationsAsync(owner, "control_plane.__ef_migrations_history");
        var domain = await CountMigrationsAsync(owner, "public.\"__EFMigrationsHistory\"");
        report.Info(control is null && domain is null
            ? "Empty database: no migration history"
            : $"Applied migrations: control plane {control ?? 0}, domain {domain ?? 0}");
    }

    private static async Task<long?> CountMigrationsAsync(NpgsqlConnection connection, string table)
    {
        if (!await Sql.ScalarAsync<bool>(connection, "SELECT to_regclass(@table) IS NOT NULL", ("table", table)))
            return null;
        return await Sql.ScalarAsync<long>(connection, $"SELECT count(*) FROM {table}");
    }
}
