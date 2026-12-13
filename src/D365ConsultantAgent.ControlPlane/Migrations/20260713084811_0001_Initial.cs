using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace D365ConsultantAgent.ControlPlane.Migrations
{
    /// <inheritdoc />
    public partial class _0001_Initial : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ff_actionlog",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    RunId = table.Column<Guid>(type: "uuid", nullable: false),
                    WorkItemId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ToolName = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Outcome = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Actor = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    PayloadJson = table.Column<string>(type: "jsonb", nullable: true),
                    ArtifactRef = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                    OccurredAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ff_actionlog", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ff_approval",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    RunId = table.Column<Guid>(type: "uuid", nullable: false),
                    Gate = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                    PlanHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    PlanArtifactRef = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                    ApprovedBy = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    ApprovedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ff_approval", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ff_clientprofile",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    DefaultPublisher = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    AllowedPublishersJson = table.Column<string>(type: "jsonb", nullable: true),
                    NamingConventionsJson = table.Column<string>(type: "jsonb", nullable: true),
                    WriteScopeJson = table.Column<string>(type: "jsonb", nullable: true),
                    IsSuspended = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ff_clientprofile", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ff_componentlock",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ComponentId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    ComponentType = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    RunId = table.Column<Guid>(type: "uuid", nullable: false),
                    WorkItemId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    AcquiredAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ExpiresAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ff_componentlock", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ff_run",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    WorkItemId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Type = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    State = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Summary = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ClosedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ff_run", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ff_usage",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    RunId = table.Column<Guid>(type: "uuid", nullable: true),
                    WorkItemId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    Quantity = table.Column<decimal>(type: "numeric", nullable: false),
                    Unit = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    MetadataJson = table.Column<string>(type: "jsonb", nullable: true),
                    OccurredAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ff_usage", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ff_actionlog_OccurredAtUtc",
                table: "ff_actionlog",
                column: "OccurredAtUtc");

            migrationBuilder.CreateIndex(
                name: "IX_ff_actionlog_RunId",
                table: "ff_actionlog",
                column: "RunId");

            migrationBuilder.CreateIndex(
                name: "IX_ff_approval_RunId_Gate",
                table: "ff_approval",
                columns: new[] { "RunId", "Gate" });

            migrationBuilder.CreateIndex(
                name: "IX_ff_clientprofile_Name",
                table: "ff_clientprofile",
                column: "Name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ff_componentlock_ComponentType_ComponentId",
                table: "ff_componentlock",
                columns: new[] { "ComponentType", "ComponentId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ff_componentlock_ExpiresAtUtc",
                table: "ff_componentlock",
                column: "ExpiresAtUtc");

            migrationBuilder.CreateIndex(
                name: "IX_ff_run_State",
                table: "ff_run",
                column: "State");

            migrationBuilder.CreateIndex(
                name: "IX_ff_run_WorkItemId",
                table: "ff_run",
                column: "WorkItemId");

            migrationBuilder.CreateIndex(
                name: "IX_ff_usage_Kind",
                table: "ff_usage",
                column: "Kind");

            migrationBuilder.CreateIndex(
                name: "IX_ff_usage_OccurredAtUtc",
                table: "ff_usage",
                column: "OccurredAtUtc");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ff_actionlog");

            migrationBuilder.DropTable(
                name: "ff_approval");

            migrationBuilder.DropTable(
                name: "ff_clientprofile");

            migrationBuilder.DropTable(
                name: "ff_componentlock");

            migrationBuilder.DropTable(
                name: "ff_run");

            migrationBuilder.DropTable(
                name: "ff_usage");
        }
    }
}
