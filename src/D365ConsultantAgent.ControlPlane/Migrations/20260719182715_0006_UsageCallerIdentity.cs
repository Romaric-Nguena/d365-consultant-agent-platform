using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace D365ConsultantAgent.ControlPlane.Migrations
{
    /// <inheritdoc />
    public partial class _0006_UsageCallerIdentity : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "UserId",
                table: "ff_usage",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "UserName",
                table: "ff_usage",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_ff_usage_UserId",
                table: "ff_usage",
                column: "UserId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_ff_usage_UserId",
                table: "ff_usage");

            migrationBuilder.DropColumn(
                name: "UserId",
                table: "ff_usage");

            migrationBuilder.DropColumn(
                name: "UserName",
                table: "ff_usage");
        }
    }
}
