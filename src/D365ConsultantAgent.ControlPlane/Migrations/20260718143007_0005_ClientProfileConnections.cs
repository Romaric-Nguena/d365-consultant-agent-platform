using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace D365ConsultantAgent.ControlPlane.Migrations
{
    /// <inheritdoc />
    public partial class _0005_ClientProfileConnections : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ConnectionsJson",
                table: "ff_clientprofile",
                type: "jsonb",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ConnectionsJson",
                table: "ff_clientprofile");
        }
    }
}
