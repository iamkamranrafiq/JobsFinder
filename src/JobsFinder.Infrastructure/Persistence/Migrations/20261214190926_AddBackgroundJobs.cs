using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace JobsFinder.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddBackgroundJobs : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "background_jobs",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Type = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    Payload = table.Column<string>(type: "jsonb", nullable: false),
                    State = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_background_jobs", x => x.Id);
                    table.ForeignKey(
                        name: "FK_background_jobs_tenants_TenantId",
                        column: x => x.TenantId,
                        principalTable: "tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_background_jobs_State_CreatedAt",
                table: "background_jobs",
                columns: new[] { "State", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_background_jobs_TenantId",
                table: "background_jobs",
                column: "TenantId");

            // F1.3: cycles are run by jobs from now on. A cycle still waiting, or cut off by the worker before this release
            // (still Running), gets a queued job in its own place, so the new worker runs or resumes it. Finished cycles
            // need none. PostgreSQL 17 has no uuidv7(), so these ids are random; nothing orders by them except as a tie-break.
            migrationBuilder.Sql("""
                INSERT INTO background_jobs ("Id", "TenantId", "Type", "Payload", "State", "CreatedAt")
                SELECT gen_random_uuid(), c."TenantId", 'Cycle', jsonb_build_object('cycleId', c."Id"), 'Queued', c."CreatedAt"
                FROM cycles AS c
                WHERE c."Status" IN ('Queued', 'Running');
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "background_jobs");
        }
    }
}
