using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace JobsFinder.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddTenantIdToTenantData : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_jobs_PostedAt",
                table: "jobs");

            migrationBuilder.DropIndex(
                name: "IX_jobs_Url",
                table: "jobs");

            migrationBuilder.DropIndex(
                name: "IX_cv_documents_UploadedAt",
                table: "cv_documents");

            migrationBuilder.AddColumn<Guid>(
                name: "TenantId",
                table: "jobs",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "TenantId",
                table: "cycles",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "TenantId",
                table: "cv_documents",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "TenantId",
                table: "candidate_profiles",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "TenantId",
                table: "apply_screenshots",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "TenantId",
                table: "apply_runs",
                type: "uuid",
                nullable: true);

            // F1.2 backfill: rows from before tenancy go to the earliest-created tenant (on a developer machine, the
            // developer's own account). With no tenant at all nobody could ever see them, so they are deleted, children
            // first. Then the columns become required.
            migrationBuilder.Sql("""
                DO $$
                DECLARE first_tenant uuid;
                BEGIN
                    SELECT "Id" INTO first_tenant FROM tenants ORDER BY "CreatedAt", "Id" LIMIT 1;
                    IF first_tenant IS NULL THEN
                        DELETE FROM cycles;
                        DELETE FROM apply_screenshots;
                        DELETE FROM apply_runs;
                        DELETE FROM candidate_profiles;
                        DELETE FROM cv_documents;
                        DELETE FROM jobs;
                    ELSE
                        UPDATE jobs SET "TenantId" = first_tenant;
                        UPDATE cycles SET "TenantId" = first_tenant;
                        UPDATE cv_documents SET "TenantId" = first_tenant;
                        UPDATE candidate_profiles SET "TenantId" = first_tenant;
                        UPDATE apply_screenshots SET "TenantId" = first_tenant;
                        UPDATE apply_runs SET "TenantId" = first_tenant;
                    END IF;
                END $$;
                """);

            migrationBuilder.AlterColumn<Guid>(
                name: "TenantId",
                table: "jobs",
                type: "uuid",
                nullable: false,
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);

            migrationBuilder.AlterColumn<Guid>(
                name: "TenantId",
                table: "cycles",
                type: "uuid",
                nullable: false,
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);

            migrationBuilder.AlterColumn<Guid>(
                name: "TenantId",
                table: "cv_documents",
                type: "uuid",
                nullable: false,
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);

            migrationBuilder.AlterColumn<Guid>(
                name: "TenantId",
                table: "candidate_profiles",
                type: "uuid",
                nullable: false,
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);

            migrationBuilder.AlterColumn<Guid>(
                name: "TenantId",
                table: "apply_screenshots",
                type: "uuid",
                nullable: false,
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);

            migrationBuilder.AlterColumn<Guid>(
                name: "TenantId",
                table: "apply_runs",
                type: "uuid",
                nullable: false,
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_jobs_TenantId_PostedAt",
                table: "jobs",
                columns: new[] { "TenantId", "PostedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_jobs_TenantId_Url",
                table: "jobs",
                columns: new[] { "TenantId", "Url" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_cycles_TenantId",
                table: "cycles",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_cv_documents_TenantId_UploadedAt",
                table: "cv_documents",
                columns: new[] { "TenantId", "UploadedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_candidate_profiles_TenantId_CreatedAt",
                table: "candidate_profiles",
                columns: new[] { "TenantId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_apply_screenshots_TenantId",
                table: "apply_screenshots",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_apply_runs_TenantId",
                table: "apply_runs",
                column: "TenantId");

            migrationBuilder.AddForeignKey(
                name: "FK_apply_runs_tenants_TenantId",
                table: "apply_runs",
                column: "TenantId",
                principalTable: "tenants",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_apply_screenshots_tenants_TenantId",
                table: "apply_screenshots",
                column: "TenantId",
                principalTable: "tenants",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_candidate_profiles_tenants_TenantId",
                table: "candidate_profiles",
                column: "TenantId",
                principalTable: "tenants",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_cv_documents_tenants_TenantId",
                table: "cv_documents",
                column: "TenantId",
                principalTable: "tenants",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_cycles_tenants_TenantId",
                table: "cycles",
                column: "TenantId",
                principalTable: "tenants",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_jobs_tenants_TenantId",
                table: "jobs",
                column: "TenantId",
                principalTable: "tenants",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_apply_runs_tenants_TenantId",
                table: "apply_runs");

            migrationBuilder.DropForeignKey(
                name: "FK_apply_screenshots_tenants_TenantId",
                table: "apply_screenshots");

            migrationBuilder.DropForeignKey(
                name: "FK_candidate_profiles_tenants_TenantId",
                table: "candidate_profiles");

            migrationBuilder.DropForeignKey(
                name: "FK_cv_documents_tenants_TenantId",
                table: "cv_documents");

            migrationBuilder.DropForeignKey(
                name: "FK_cycles_tenants_TenantId",
                table: "cycles");

            migrationBuilder.DropForeignKey(
                name: "FK_jobs_tenants_TenantId",
                table: "jobs");

            migrationBuilder.DropIndex(
                name: "IX_jobs_TenantId_PostedAt",
                table: "jobs");

            migrationBuilder.DropIndex(
                name: "IX_jobs_TenantId_Url",
                table: "jobs");

            migrationBuilder.DropIndex(
                name: "IX_cycles_TenantId",
                table: "cycles");

            migrationBuilder.DropIndex(
                name: "IX_cv_documents_TenantId_UploadedAt",
                table: "cv_documents");

            migrationBuilder.DropIndex(
                name: "IX_candidate_profiles_TenantId_CreatedAt",
                table: "candidate_profiles");

            migrationBuilder.DropIndex(
                name: "IX_apply_screenshots_TenantId",
                table: "apply_screenshots");

            migrationBuilder.DropIndex(
                name: "IX_apply_runs_TenantId",
                table: "apply_runs");

            migrationBuilder.DropColumn(
                name: "TenantId",
                table: "jobs");

            migrationBuilder.DropColumn(
                name: "TenantId",
                table: "cycles");

            migrationBuilder.DropColumn(
                name: "TenantId",
                table: "cv_documents");

            migrationBuilder.DropColumn(
                name: "TenantId",
                table: "candidate_profiles");

            migrationBuilder.DropColumn(
                name: "TenantId",
                table: "apply_screenshots");

            migrationBuilder.DropColumn(
                name: "TenantId",
                table: "apply_runs");

            migrationBuilder.CreateIndex(
                name: "IX_jobs_PostedAt",
                table: "jobs",
                column: "PostedAt");

            // Fails, and so stops the rollback, if two tenants saved the same job URL: the old index was global. Resolve
            // those rows by hand first; Down never deletes a user's data silently. The tenant assignment itself is lost.
            migrationBuilder.CreateIndex(
                name: "IX_jobs_Url",
                table: "jobs",
                column: "Url",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_cv_documents_UploadedAt",
                table: "cv_documents",
                column: "UploadedAt");
        }
    }
}
