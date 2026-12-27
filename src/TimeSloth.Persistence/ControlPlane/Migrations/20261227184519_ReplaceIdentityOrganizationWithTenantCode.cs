using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TimeSloth.Persistence.ControlPlane.Migrations
{
    /// <inheritdoc />
    public partial class ReplaceIdentityOrganizationWithTenantCode : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.RenameColumn(
                name: "identity_organization_id",
                schema: "control_plane",
                table: "tenants",
                newName: "code");

            migrationBuilder.RenameIndex(
                name: "ux_tenants_identity_organization_id",
                schema: "control_plane",
                table: "tenants",
                newName: "ux_tenants_code");

            // The column stays, its meaning does not: what it holds is an organization
            // id, and a tenant's code comes from its name ("TimeSloth" becomes
            // timesloth), made to fit what Tenant.Create accepts. The id completes one
            // that is too short, or that two tenants would share. A plain UPDATE is
            // right here: the registry is not under row-level security.
            migrationBuilder.Sql("""
                WITH slug AS (
                    SELECT id, trim(both '-' from left(trim(both '-' from
                               regexp_replace(lower(name), '[^a-z0-9]+', '-', 'g')), 30)) AS base
                      FROM control_plane.tenants
                ), ranked AS (
                    SELECT id, base, row_number() OVER (PARTITION BY base ORDER BY id) AS n FROM slug
                )
                UPDATE control_plane.tenants t
                   SET code = CASE
                           WHEN length(r.base) < 2 THEN 'tenant-' || left(t.id::text, 8)
                           WHEN r.n > 1 THEN r.base || '-' || left(t.id::text, 8)
                           ELSE r.base
                       END
                  FROM ranked r
                 WHERE r.id = t.id;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The organization ids are gone: the column gets its name back but keeps the
            // codes, and the real ids must be written back by hand.
            migrationBuilder.RenameColumn(
                name: "code",
                schema: "control_plane",
                table: "tenants",
                newName: "identity_organization_id");

            migrationBuilder.RenameIndex(
                name: "ux_tenants_code",
                schema: "control_plane",
                table: "tenants",
                newName: "ux_tenants_identity_organization_id");
        }
    }
}
