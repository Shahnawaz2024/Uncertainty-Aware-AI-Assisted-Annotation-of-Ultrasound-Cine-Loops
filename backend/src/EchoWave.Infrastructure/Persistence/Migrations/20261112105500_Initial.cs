using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace EchoWave.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class Initial : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "audit_log",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityAlwaysColumn),
                    at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: true),
                    action = table.Column<string>(type: "text", nullable: false),
                    entity_type = table.Column<string>(type: "text", nullable: false),
                    entity_id = table.Column<Guid>(type: "uuid", nullable: false),
                    loop_id = table.Column<Guid>(type: "uuid", nullable: true),
                    details_json = table.Column<string>(type: "jsonb", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_audit_log", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "datasets",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    description = table.Column<string>(type: "text", nullable: true),
                    lv_cavity_threshold = table.Column<double>(type: "double precision", nullable: false),
                    myocardium_threshold = table.Column<double>(type: "double precision", nullable: false),
                    left_atrium_threshold = table.Column<double>(type: "double precision", nullable: false),
                    minimum_anchors = table.Column<int>(type: "integer", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_datasets", x => x.id);
                    table.CheckConstraint("ck_datasets_minimum_anchors", "minimum_anchors >= 2");
                    table.CheckConstraint("ck_datasets_thresholds", "lv_cavity_threshold > 0 AND lv_cavity_threshold < 1 AND myocardium_threshold > 0 AND myocardium_threshold < 1 AND left_atrium_threshold > 0 AND left_atrium_threshold < 1");
                });

            migrationBuilder.CreateTable(
                name: "model_versions",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    model_id = table.Column<string>(type: "text", nullable: false),
                    version = table.Column<string>(type: "text", nullable: false),
                    first_seen_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_model_versions", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "users",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    username = table.Column<string>(type: "text", nullable: false),
                    display_name = table.Column<string>(type: "text", nullable: false),
                    role = table.Column<string>(type: "text", nullable: false),
                    password_hash = table.Column<string>(type: "text", nullable: false),
                    is_suspended = table.Column<bool>(type: "boolean", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_users", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "annotation_tasks",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    dataset_id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    target_structure = table.Column<string>(type: "text", nullable: false),
                    annotation_type = table.Column<string>(type: "text", nullable: false),
                    threshold_override = table.Column<double>(type: "double precision", nullable: true),
                    annotator_id = table.Column<Guid>(type: "uuid", nullable: false),
                    reviewer_id = table.Column<Guid>(type: "uuid", nullable: false),
                    status = table.Column<string>(type: "text", nullable: false),
                    due_date = table.Column<DateOnly>(type: "date", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_annotation_tasks", x => x.id);
                    table.CheckConstraint("ck_annotation_tasks_annotator_is_not_reviewer", "annotator_id <> reviewer_id");
                    table.CheckConstraint("ck_annotation_tasks_threshold_override", "threshold_override IS NULL OR threshold_override > 0 AND threshold_override < 1");
                    table.ForeignKey(
                        name: "fk_annotation_tasks_datasets_dataset_id",
                        column: x => x.dataset_id,
                        principalTable: "datasets",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_annotation_tasks_users_annotator_id",
                        column: x => x.annotator_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_annotation_tasks_users_reviewer_id",
                        column: x => x.reviewer_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "export_jobs",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    requested_by = table.Column<Guid>(type: "uuid", nullable: false),
                    status = table.Column<string>(type: "text", nullable: false),
                    zip_path = table.Column<string>(type: "text", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    finished_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_export_jobs", x => x.id);
                    table.ForeignKey(
                        name: "fk_export_jobs_users_requested_by",
                        column: x => x.requested_by,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "cine_loops",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    dataset_id = table.Column<Guid>(type: "uuid", nullable: false),
                    task_id = table.Column<Guid>(type: "uuid", nullable: true),
                    name = table.Column<string>(type: "text", nullable: false),
                    source_path = table.Column<string>(type: "text", nullable: false),
                    source_sha256 = table.Column<string>(type: "text", nullable: false),
                    frame_count = table.Column<int>(type: "integer", nullable: false),
                    width = table.Column<int>(type: "integer", nullable: false),
                    height = table.Column<int>(type: "integer", nullable: false),
                    frame_rate = table.Column<double>(type: "double precision", nullable: true),
                    status = table.Column<string>(type: "text", nullable: false),
                    latest_version = table.Column<int>(type: "integer", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_cine_loops", x => x.id);
                    table.CheckConstraint("ck_cine_loops_frame_count", "frame_count BETWEEN 2 AND 300");
                    table.ForeignKey(
                        name: "fk_cine_loops_annotation_tasks_task_id",
                        column: x => x.task_id,
                        principalTable: "annotation_tasks",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_cine_loops_datasets_dataset_id",
                        column: x => x.dataset_id,
                        principalTable: "datasets",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "anchor_frames",
                columns: table => new
                {
                    loop_id = table.Column<Guid>(type: "uuid", nullable: false),
                    frame_index = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_anchor_frames", x => new { x.loop_id, x.frame_index });
                    table.ForeignKey(
                        name: "fk_anchor_frames_cine_loops_loop_id",
                        column: x => x.loop_id,
                        principalTable: "cine_loops",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "annotation_set_versions",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    loop_id = table.Column<Guid>(type: "uuid", nullable: false),
                    number = table.Column<int>(type: "integer", nullable: false),
                    kind = table.Column<string>(type: "text", nullable: false),
                    based_on_number = table.Column<int>(type: "integer", nullable: true),
                    manifest_path = table.Column<string>(type: "text", nullable: false),
                    created_by = table.Column<Guid>(type: "uuid", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_annotation_set_versions", x => x.id);
                    table.ForeignKey(
                        name: "fk_annotation_set_versions_cine_loops_loop_id",
                        column: x => x.loop_id,
                        principalTable: "cine_loops",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_annotation_set_versions_users_created_by",
                        column: x => x.created_by,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "annotations",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    loop_id = table.Column<Guid>(type: "uuid", nullable: false),
                    frame_index = table.Column<int>(type: "integer", nullable: false),
                    scope = table.Column<string>(type: "text", nullable: false),
                    version_number = table.Column<int>(type: "integer", nullable: true),
                    current_revision_no = table.Column<int>(type: "integer", nullable: false),
                    is_out_of_date = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_annotations", x => x.id);
                    table.ForeignKey(
                        name: "fk_annotations_cine_loops_loop_id",
                        column: x => x.loop_id,
                        principalTable: "cine_loops",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "frames",
                columns: table => new
                {
                    loop_id = table.Column<Guid>(type: "uuid", nullable: false),
                    frame_index = table.Column<int>(type: "integer", nullable: false),
                    image_path = table.Column<string>(type: "text", nullable: false),
                    sha256 = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_frames", x => new { x.loop_id, x.frame_index });
                    table.ForeignKey(
                        name: "fk_frames_cine_loops_loop_id",
                        column: x => x.loop_id,
                        principalTable: "cine_loops",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "loop_returns",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    loop_id = table.Column<Guid>(type: "uuid", nullable: false),
                    version_number = table.Column<int>(type: "integer", nullable: false),
                    reason = table.Column<string>(type: "text", nullable: false),
                    reviewer_id = table.Column<Guid>(type: "uuid", nullable: false),
                    returned_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_loop_returns", x => x.id);
                    table.ForeignKey(
                        name: "fk_loop_returns_cine_loops_loop_id",
                        column: x => x.loop_id,
                        principalTable: "cine_loops",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_loop_returns_users_reviewer_id",
                        column: x => x.reviewer_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "propagation_jobs",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    loop_id = table.Column<Guid>(type: "uuid", nullable: false),
                    purpose = table.Column<string>(type: "text", nullable: false),
                    status = table.Column<string>(type: "text", nullable: false),
                    model_id = table.Column<string>(type: "text", nullable: false),
                    requested_by = table.Column<Guid>(type: "uuid", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    finished_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    cancel_requested = table.Column<bool>(type: "boolean", nullable: false),
                    error = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_propagation_jobs", x => x.id);
                    table.ForeignKey(
                        name: "fk_propagation_jobs_cine_loops_loop_id",
                        column: x => x.loop_id,
                        principalTable: "cine_loops",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_propagation_jobs_users_requested_by",
                        column: x => x.requested_by,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "review_decisions",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    loop_id = table.Column<Guid>(type: "uuid", nullable: false),
                    version_number = table.Column<int>(type: "integer", nullable: false),
                    frame_index = table.Column<int>(type: "integer", nullable: false),
                    decision = table.Column<string>(type: "text", nullable: false),
                    is_trusted = table.Column<bool>(type: "boolean", nullable: false),
                    reviewer_id = table.Column<Guid>(type: "uuid", nullable: false),
                    decided_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_review_decisions", x => x.id);
                    table.ForeignKey(
                        name: "fk_review_decisions_cine_loops_loop_id",
                        column: x => x.loop_id,
                        principalTable: "cine_loops",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_review_decisions_users_reviewer_id",
                        column: x => x.reviewer_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "annotation_revisions",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    annotation_id = table.Column<Guid>(type: "uuid", nullable: false),
                    revision_no = table.Column<int>(type: "integer", nullable: false),
                    origin = table.Column<string>(type: "text", nullable: false),
                    mask_path = table.Column<string>(type: "text", nullable: true),
                    mask_sha256 = table.Column<string>(type: "text", nullable: true),
                    box = table.Column<string>(type: "jsonb", nullable: true),
                    author_id = table.Column<Guid>(type: "uuid", nullable: true),
                    model_version_id = table.Column<Guid>(type: "uuid", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_annotation_revisions", x => x.id);
                    table.ForeignKey(
                        name: "fk_annotation_revisions_annotations_annotation_id",
                        column: x => x.annotation_id,
                        principalTable: "annotations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_annotation_revisions_model_versions_model_version_id",
                        column: x => x.model_version_id,
                        principalTable: "model_versions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_annotation_revisions_users_author_id",
                        column: x => x.author_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "propagation_frame_results",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    job_id = table.Column<Guid>(type: "uuid", nullable: false),
                    frame_index = table.Column<int>(type: "integer", nullable: false),
                    method = table.Column<string>(type: "text", nullable: false),
                    fused_mask_path = table.Column<string>(type: "text", nullable: false),
                    forward_mask_path = table.Column<string>(type: "text", nullable: true),
                    backward_mask_path = table.Column<string>(type: "text", nullable: true),
                    uncertainty = table.Column<double>(type: "double precision", nullable: true),
                    agreement = table.Column<double>(type: "double precision", nullable: true),
                    score = table.Column<double>(type: "double precision", nullable: true),
                    is_flagged = table.Column<bool>(type: "boolean", nullable: false),
                    flag_reason = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_propagation_frame_results", x => x.id);
                    table.ForeignKey(
                        name: "fk_propagation_frame_results_propagation_jobs_job_id",
                        column: x => x.job_id,
                        principalTable: "propagation_jobs",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "propagation_intervals",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    job_id = table.Column<Guid>(type: "uuid", nullable: false),
                    start = table.Column<int>(type: "integer", nullable: false),
                    end = table.Column<int>(type: "integer", nullable: false),
                    status = table.Column<string>(type: "text", nullable: false),
                    error = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_propagation_intervals", x => x.id);
                    table.ForeignKey(
                        name: "fk_propagation_intervals_propagation_jobs_job_id",
                        column: x => x.job_id,
                        principalTable: "propagation_jobs",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_annotation_revisions_annotation_id_revision_no",
                table: "annotation_revisions",
                columns: new[] { "annotation_id", "revision_no" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_annotation_revisions_author_id",
                table: "annotation_revisions",
                column: "author_id");

            migrationBuilder.CreateIndex(
                name: "ix_annotation_revisions_model_version_id",
                table: "annotation_revisions",
                column: "model_version_id");

            migrationBuilder.CreateIndex(
                name: "ix_annotation_set_versions_created_by",
                table: "annotation_set_versions",
                column: "created_by");

            migrationBuilder.CreateIndex(
                name: "ix_annotation_set_versions_loop_id_number",
                table: "annotation_set_versions",
                columns: new[] { "loop_id", "number" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_annotation_tasks_annotator_id",
                table: "annotation_tasks",
                column: "annotator_id");

            migrationBuilder.CreateIndex(
                name: "ix_annotation_tasks_dataset_id",
                table: "annotation_tasks",
                column: "dataset_id");

            migrationBuilder.CreateIndex(
                name: "ix_annotation_tasks_reviewer_id",
                table: "annotation_tasks",
                column: "reviewer_id");

            migrationBuilder.CreateIndex(
                name: "ix_annotations_loop_id_frame_index_scope_version_number",
                table: "annotations",
                columns: new[] { "loop_id", "frame_index", "scope", "version_number" },
                unique: true)
                .Annotation("Npgsql:NullsDistinct", false);

            migrationBuilder.CreateIndex(
                name: "ix_audit_log_loop_id",
                table: "audit_log",
                column: "loop_id");

            migrationBuilder.CreateIndex(
                name: "ix_cine_loops_dataset_id_source_sha256",
                table: "cine_loops",
                columns: new[] { "dataset_id", "source_sha256" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_cine_loops_task_id",
                table: "cine_loops",
                column: "task_id");

            migrationBuilder.CreateIndex(
                name: "ix_datasets_name",
                table: "datasets",
                column: "name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_export_jobs_requested_by",
                table: "export_jobs",
                column: "requested_by");

            migrationBuilder.CreateIndex(
                name: "ix_loop_returns_loop_id",
                table: "loop_returns",
                column: "loop_id");

            migrationBuilder.CreateIndex(
                name: "ix_loop_returns_reviewer_id",
                table: "loop_returns",
                column: "reviewer_id");

            migrationBuilder.CreateIndex(
                name: "ix_model_versions_model_id_version",
                table: "model_versions",
                columns: new[] { "model_id", "version" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_propagation_frame_results_job_id_frame_index",
                table: "propagation_frame_results",
                columns: new[] { "job_id", "frame_index" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_propagation_intervals_job_id_start",
                table: "propagation_intervals",
                columns: new[] { "job_id", "start" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_propagation_jobs_requested_by",
                table: "propagation_jobs",
                column: "requested_by");

            migrationBuilder.CreateIndex(
                name: "ux_propagation_jobs_one_active_per_loop",
                table: "propagation_jobs",
                column: "loop_id",
                unique: true,
                filter: "status IN ('Queued', 'Running')");

            migrationBuilder.CreateIndex(
                name: "ix_review_decisions_loop_id_version_number_frame_index",
                table: "review_decisions",
                columns: new[] { "loop_id", "version_number", "frame_index" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_review_decisions_reviewer_id",
                table: "review_decisions",
                column: "reviewer_id");

            migrationBuilder.CreateIndex(
                name: "ix_users_username",
                table: "users",
                column: "username",
                unique: true);

            // Append-only rows (LLD 9.2): the audit log never changes, and revisions and versions are never updated.
            migrationBuilder.Sql("""
                CREATE FUNCTION reject_change() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    RAISE EXCEPTION '% rows cannot be changed (% refused)', TG_TABLE_NAME, TG_OP;
                END $$;
                CREATE TRIGGER audit_log_append_only BEFORE UPDATE OR DELETE ON audit_log
                    FOR EACH ROW EXECUTE FUNCTION reject_change();
                CREATE TRIGGER annotation_revisions_never_updated BEFORE UPDATE ON annotation_revisions
                    FOR EACH ROW EXECUTE FUNCTION reject_change();
                CREATE TRIGGER annotation_set_versions_never_updated BEFORE UPDATE ON annotation_set_versions
                    FOR EACH ROW EXECUTE FUNCTION reject_change();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP TRIGGER IF EXISTS audit_log_append_only ON audit_log;
                DROP TRIGGER IF EXISTS annotation_revisions_never_updated ON annotation_revisions;
                DROP TRIGGER IF EXISTS annotation_set_versions_never_updated ON annotation_set_versions;
                DROP FUNCTION IF EXISTS reject_change();
                """);

            migrationBuilder.DropTable(
                name: "anchor_frames");

            migrationBuilder.DropTable(
                name: "annotation_revisions");

            migrationBuilder.DropTable(
                name: "annotation_set_versions");

            migrationBuilder.DropTable(
                name: "audit_log");

            migrationBuilder.DropTable(
                name: "export_jobs");

            migrationBuilder.DropTable(
                name: "frames");

            migrationBuilder.DropTable(
                name: "loop_returns");

            migrationBuilder.DropTable(
                name: "propagation_frame_results");

            migrationBuilder.DropTable(
                name: "propagation_intervals");

            migrationBuilder.DropTable(
                name: "review_decisions");

            migrationBuilder.DropTable(
                name: "annotations");

            migrationBuilder.DropTable(
                name: "model_versions");

            migrationBuilder.DropTable(
                name: "propagation_jobs");

            migrationBuilder.DropTable(
                name: "cine_loops");

            migrationBuilder.DropTable(
                name: "annotation_tasks");

            migrationBuilder.DropTable(
                name: "datasets");

            migrationBuilder.DropTable(
                name: "users");
        }
    }
}
