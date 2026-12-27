using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TimeSloth.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddMembershipSelfLookup : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ux_memberships_email",
                table: "memberships");

            migrationBuilder.DropIndex(
                name: "ux_memberships_user_sub",
                table: "memberships");

            migrationBuilder.CreateIndex(
                name: "ux_memberships_email",
                table: "memberships",
                column: "email",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ux_memberships_user_sub",
                table: "memberships",
                column: "user_sub",
                unique: true,
                filter: "user_sub IS NOT NULL");

            // The tenant is found from the person (ADR-0040), so a session must be able
            // to read ONE row of this table before any tenant is set: its own, or the
            // unclaimed invite sent to its verified address. FOR SELECT only, so every
            // write stays under the tenant policy; and with neither setting present it
            // matches nothing. MembershipLocator is the only code that sets them.
            migrationBuilder.Sql("""
                CREATE POLICY memberships_self_lookup ON memberships FOR SELECT
                    USING (
                        user_sub = NULLIF(current_setting('app.lookup_sub', true), '')
                        OR (user_sub IS NULL
                            AND email = NULLIF(current_setting('app.lookup_email', true), '')::citext));
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP POLICY IF EXISTS memberships_self_lookup ON memberships;");

            migrationBuilder.DropIndex(
                name: "ux_memberships_email",
                table: "memberships");

            migrationBuilder.DropIndex(
                name: "ux_memberships_user_sub",
                table: "memberships");

            migrationBuilder.CreateIndex(
                name: "ux_memberships_email",
                table: "memberships",
                columns: new[] { "tenant_id", "email" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ux_memberships_user_sub",
                table: "memberships",
                columns: new[] { "tenant_id", "user_sub" },
                unique: true,
                filter: "user_sub IS NOT NULL");
        }
    }
}
