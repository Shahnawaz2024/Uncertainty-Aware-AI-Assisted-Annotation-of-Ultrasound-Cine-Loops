using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EchoWave.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// Two roles (DECISIONS 37): Expert Reviewers become Annotators and a task no longer names a reviewer. Decisions,
    /// returns and versions keep the id of whoever made them.
    /// </summary>
    public partial class TwoRoles : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("UPDATE users SET role = 'Annotator' WHERE role = 'ExpertReviewer';");

            migrationBuilder.DropForeignKey(
                name: "fk_annotation_tasks_users_reviewer_id",
                table: "annotation_tasks");

            migrationBuilder.DropIndex(
                name: "ix_annotation_tasks_reviewer_id",
                table: "annotation_tasks");

            migrationBuilder.DropCheckConstraint(
                name: "ck_annotation_tasks_annotator_is_not_reviewer",
                table: "annotation_tasks");

            migrationBuilder.DropColumn(
                name: "reviewer_id",
                table: "annotation_tasks");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            throw new NotSupportedException("TwoRoles cannot be undone: which Annotators were Expert Reviewers, and each task's reviewer, are not kept.");
        }
    }
}
