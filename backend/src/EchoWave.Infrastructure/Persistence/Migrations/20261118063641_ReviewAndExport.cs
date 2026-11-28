using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EchoWave.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ReviewAndExport : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "rejected_frame",
                table: "propagation_jobs",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "version_number",
                table: "propagation_jobs",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "error",
                table: "export_jobs",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<List<Guid>>(
                name: "loop_ids",
                table: "export_jobs",
                type: "uuid[]",
                nullable: false,
                defaultValueSql: "'{}'::uuid[]");

            migrationBuilder.AddColumn<string>(
                name: "scope",
                table: "export_jobs",
                type: "text",
                nullable: false,
                defaultValue: "Loops");

            migrationBuilder.AddColumn<Guid>(
                name: "scope_id",
                table: "export_jobs",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "size_bytes",
                table: "export_jobs",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "ck_propagation_jobs_repropagation",
                table: "propagation_jobs",
                sql: "(purpose = 'Repropagation') = (version_number IS NOT NULL AND rejected_frame IS NOT NULL)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_propagation_jobs_repropagation",
                table: "propagation_jobs");

            migrationBuilder.DropColumn(
                name: "rejected_frame",
                table: "propagation_jobs");

            migrationBuilder.DropColumn(
                name: "version_number",
                table: "propagation_jobs");

            migrationBuilder.DropColumn(
                name: "error",
                table: "export_jobs");

            migrationBuilder.DropColumn(
                name: "loop_ids",
                table: "export_jobs");

            migrationBuilder.DropColumn(
                name: "scope",
                table: "export_jobs");

            migrationBuilder.DropColumn(
                name: "scope_id",
                table: "export_jobs");

            migrationBuilder.DropColumn(
                name: "size_bytes",
                table: "export_jobs");
        }
    }
}
