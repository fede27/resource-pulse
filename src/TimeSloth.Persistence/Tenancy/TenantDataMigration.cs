using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.EntityFrameworkCore.Migrations.Operations.Builders;

namespace TimeSloth.Persistence.Tenancy;

/// <summary>
/// The only way a migration writes tenant rows (ADR-0039): once per tenant, with
/// <c>app.tenant_id</c> set, so the statement goes through the row-level security
/// policies instead of being silently filtered by them.
/// </summary>
/// <remarks>
/// <para>
/// Every tenant table is <c>FORCE ROW LEVEL SECURITY</c>, and a migration runs as the
/// owner, which on a managed instance is not a superuser. With no tenant set, the
/// policies match nothing, so a plain <c>UPDATE</c> touches <b>0 rows and reports no
/// error</b> (verified on the rehearsal 2026-10-26: 0 of 70). Dev never shows it:
/// there the owner is <c>postgres</c>, and a superuser bypasses RLS.
/// </para>
/// <para>
/// The alternative — a policy clause admitting the owner role — was rejected: it
/// would make the owner connection see every tenant, which is exactly what
/// <c>FORCE</c> exists to prevent. This keeps the policies as they are and makes the
/// tenant explicit instead, the same way the request path and the sweep do.
/// </para>
/// <para>
/// The tenants are read from <c>control_plane.tenants</c> (not under RLS, owned by the
/// same role). A row whose tenant is not registered is not touched: nobody can read
/// it either. The setting is transaction-local and EF runs each migration in a
/// transaction, so it cannot leak past the migration.
/// </para>
/// <para>
/// <c>TenantDataMigrationTests</c> audits every migration: one that writes a tenant
/// table any other way fails the test suite.
/// </para>
/// </remarks>
public static class TenantDataMigration
{
    /// <summary>
    /// The marker the generated SQL starts with. The migration audit looks for it.
    /// </summary>
    public const string Marker = "-- tenant-data-migration (ADR-0039)";

    /// <summary>
    /// The current tenant inside <see cref="SqlForEachTenant"/>, for an <c>INSERT</c>
    /// that must stamp <c>tenant_id</c> (the policies' <c>WITH CHECK</c> refuses any
    /// other value).
    /// </summary>
    public const string CurrentTenant = "current_setting('app.tenant_id')::uuid";

    private const string Delimiter = "$tenant_migration$";

    /// <summary>
    /// Runs <paramref name="dml"/> once per registered tenant, inside that tenant's
    /// scope. <paramref name="dml"/> is PL/pgSQL statement text: <c>UPDATE</c>,
    /// <c>INSERT</c>, <c>DELETE</c>, each ending with a semicolon — no bare
    /// <c>SELECT</c>, and no tenant filter of its own (the policies are the filter).
    /// </summary>
    public static OperationBuilder<SqlOperation> SqlForEachTenant(this MigrationBuilder migrationBuilder, string dml) =>
        migrationBuilder.Sql(ForEachTenantSql(dml));

    /// <summary>The SQL <see cref="SqlForEachTenant"/> emits; exposed for tests.</summary>
    public static string ForEachTenantSql(string dml)
    {
        if (string.IsNullOrWhiteSpace(dml))
            throw new ArgumentException("A tenant data migration needs a statement.", nameof(dml));
        if (dml.Contains(Delimiter, StringComparison.Ordinal))
            throw new ArgumentException($"The statement must not contain {Delimiter}.", nameof(dml));
        if (dml.Contains("set_config", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException(
                $"The statement must not set {TenantSessionInterceptor.SessionVariable} itself: the loop does. Read it through {nameof(CurrentTenant)}.",
                nameof(dml));

        return $"""
            {Marker}
            DO {Delimiter}
            DECLARE
                _tenant uuid;
            BEGIN
                -- No registry means no tenant, and so no tenant row to migrate
                -- (a database migrated without its control plane).
                IF to_regclass('control_plane.tenants') IS NULL THEN
                    RETURN;
                END IF;

                FOR _tenant IN SELECT id FROM control_plane.tenants ORDER BY id LOOP
                    PERFORM set_config('{TenantSessionInterceptor.SessionVariable}', _tenant::text, true);
            {dml.TrimEnd()}
                END LOOP;

                PERFORM set_config('{TenantSessionInterceptor.SessionVariable}', '', true);
            END
            {Delimiter};
            """;
    }
}
