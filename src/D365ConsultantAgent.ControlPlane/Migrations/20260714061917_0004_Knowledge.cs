using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace D365ConsultantAgent.ControlPlane.Migrations
{
    /// <inheritdoc />
    public partial class _0004_Knowledge : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ff_kn_component",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    SnapshotId = table.Column<Guid>(type: "uuid", nullable: false),
                    ComponentType = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Name = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    DisplayName = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    ParentTable = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    DataJson = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ff_kn_component", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ff_kn_snapshot",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TakenAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ComponentCount = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ff_kn_snapshot", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ff_kn_component_ComponentType_Name",
                table: "ff_kn_component",
                columns: new[] { "ComponentType", "Name" });

            migrationBuilder.CreateIndex(
                name: "IX_ff_kn_component_ParentTable",
                table: "ff_kn_component",
                column: "ParentTable");

            migrationBuilder.CreateIndex(
                name: "IX_ff_kn_component_SnapshotId",
                table: "ff_kn_component",
                column: "SnapshotId");

            migrationBuilder.CreateIndex(
                name: "IX_ff_kn_snapshot_TakenAtUtc",
                table: "ff_kn_snapshot",
                column: "TakenAtUtc");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ff_kn_component");

            migrationBuilder.DropTable(
                name: "ff_kn_snapshot");
        }
    }
}
