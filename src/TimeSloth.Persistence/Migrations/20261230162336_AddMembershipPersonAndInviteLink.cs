using System;
using Microsoft.EntityFrameworkCore.Migrations;
using TimeSloth.Persistence.Tenancy;

#nullable disable

namespace TimeSloth.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddMembershipPersonAndInviteLink : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "invite_token_expires_at",
                table: "memberships",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "invite_token_hash",
                table: "memberships",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "resource_id",
                table: "memberships",
                type: "uuid",
                nullable: true);

            // The link moves to the side that knows the user before their first sign-in
            // (ADR-0042). One that pointed at nobody's membership is lost: it had no use.
            migrationBuilder.SqlForEachTenant("""
                    UPDATE memberships m SET resource_id = r.id
                      FROM resources r
                     WHERE r.user_sub = m.user_sub;
                """);

            migrationBuilder.CreateIndex(
                name: "ux_memberships_invite_token_hash",
                table: "memberships",
                column: "invite_token_hash",
                unique: true,
                filter: "invite_token_hash IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ux_memberships_resource_id",
                table: "memberships",
                column: "resource_id",
                unique: true,
                filter: "resource_id IS NOT NULL");

            migrationBuilder.AddForeignKey(
                name: "fk_memberships_resources_resource_id",
                table: "memberships",
                column: "resource_id",
                principalTable: "resources",
                principalColumn: "id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.DropIndex(
                name: "ux_resources_user_sub",
                table: "resources");

            migrationBuilder.DropColumn(
                name: "user_sub",
                table: "resources");

            // One more way to be led to ONE row before any tenant is set: the link of an
            // invitation, by the hash of its token. Same policy, still FOR SELECT only, and
            // MembershipLocator is still the only code that sets these.
            migrationBuilder.Sql("""
                ALTER POLICY memberships_self_lookup ON memberships
                    USING (
                        user_sub = NULLIF(current_setting('app.lookup_sub', true), '')
                        OR (user_sub IS NULL
                            AND email = NULLIF(current_setting('app.lookup_email', true), '')::citext)
                        OR invite_token_hash = NULLIF(current_setting('app.lookup_invite', true), ''));
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                ALTER POLICY memberships_self_lookup ON memberships
                    USING (
                        user_sub = NULLIF(current_setting('app.lookup_sub', true), '')
                        OR (user_sub IS NULL
                            AND email = NULLIF(current_setting('app.lookup_email', true), '')::citext));
                """);

            migrationBuilder.AddColumn<string>(
                name: "user_sub",
                table: "resources",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);

            // An invite nobody has accepted has no subject to give back.
            migrationBuilder.SqlForEachTenant("""
                    UPDATE resources r SET user_sub = m.user_sub
                      FROM memberships m
                     WHERE m.resource_id = r.id;
                """);

            migrationBuilder.DropForeignKey(
                name: "fk_memberships_resources_resource_id",
                table: "memberships");

            migrationBuilder.DropIndex(
                name: "ux_memberships_invite_token_hash",
                table: "memberships");

            migrationBuilder.DropIndex(
                name: "ux_memberships_resource_id",
                table: "memberships");

            migrationBuilder.DropColumn(
                name: "invite_token_expires_at",
                table: "memberships");

            migrationBuilder.DropColumn(
                name: "invite_token_hash",
                table: "memberships");

            migrationBuilder.DropColumn(
                name: "resource_id",
                table: "memberships");

            migrationBuilder.CreateIndex(
                name: "ux_resources_user_sub",
                table: "resources",
                columns: new[] { "tenant_id", "user_sub" },
                unique: true,
                filter: "user_sub IS NOT NULL");
        }
    }
}
