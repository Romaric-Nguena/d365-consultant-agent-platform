using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace D365ConsultantAgent.ControlPlane.Migrations
{
    /// <inheritdoc />
    public partial class _0003_RunBeforeSnapshot : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "BeforeSnapshotAtUtc",
                table: "ff_run",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "BeforeSnapshotAtUtc",
                table: "ff_run");
        }
    }
}
