using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace JobsFinder.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddBackgroundJobRetries : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "Attempts",
                table: "background_jobs",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "LastError",
                table: "background_jobs",
                type: "character varying(2000)",
                maxLength: 2000,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "NextRunAt",
                table: "background_jobs",
                type: "timestamp with time zone",
                nullable: true);

            // F1.3-BR2: a job that was ever started has used at least one attempt; one never started has used none and is
            // due at once (NextRunAt stays null). Every dead letter carries an error (F1.3-AC2): the ones failed before this
            // release had theirs written to the worker log only.
            migrationBuilder.Sql("""
                UPDATE background_jobs SET "Attempts" = 1 WHERE "StartedAt" IS NOT NULL;
                UPDATE background_jobs
                SET "LastError" = 'Failed before F1.3 stored job errors; see the worker log around CompletedAt.'
                WHERE "State" = 'Failed';
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Attempts",
                table: "background_jobs");

            migrationBuilder.DropColumn(
                name: "LastError",
                table: "background_jobs");

            migrationBuilder.DropColumn(
                name: "NextRunAt",
                table: "background_jobs");
        }
    }
}
