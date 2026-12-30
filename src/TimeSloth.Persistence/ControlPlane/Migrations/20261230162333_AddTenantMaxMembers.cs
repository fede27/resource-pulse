using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TimeSloth.Persistence.ControlPlane.Migrations
{
    /// <inheritdoc />
    public partial class AddTenantMaxMembers : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "max_members",
                schema: "control_plane",
                table: "tenants",
                type: "integer",
                nullable: false,
                defaultValue: 5);

            migrationBuilder.AddCheckConstraint(
                name: "ck_tenants_max_members",
                schema: "control_plane",
                table: "tenants",
                sql: "max_members >= 1");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_tenants_max_members",
                schema: "control_plane",
                table: "tenants");

            migrationBuilder.DropColumn(
                name: "max_members",
                schema: "control_plane",
                table: "tenants");
        }
    }
}
