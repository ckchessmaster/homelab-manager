using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ControlPlane.Api.Migrations
{
    /// <inheritdoc />
    public partial class AddMultiHostRemediationScriptRuns : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "script_runs",
                schema: "controlplane",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    parent_run_id = table.Column<Guid>(type: "uuid", nullable: true),
                    title = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    description = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    os_type = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    shell = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    script_body = table.Column<string>(type: "text", nullable: false),
                    script_sha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    run_elevated = table.Column<bool>(type: "boolean", nullable: false),
                    timeout_seconds = table.Column<int>(type: "integer", nullable: false),
                    max_concurrency = table.Column<int>(type: "integer", nullable: false),
                    canary_first = table.Column<bool>(type: "boolean", nullable: false),
                    canary_host_id = table.Column<Guid>(type: "uuid", nullable: true),
                    stop_on_failure_threshold = table.Column<int>(type: "integer", nullable: false),
                    trigger_post_scan = table.Column<bool>(type: "boolean", nullable: false),
                    status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    created_by = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    approved_by = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    approved_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    cancelled_by = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    cancelled_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    cancel_reason = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    linked_finding_ids_json = table.Column<string>(type: "text", nullable: true),
                    linked_cve_ids_json = table.Column<string>(type: "text", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    completed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_script_runs", x => x.id);
                    table.ForeignKey(
                        name: "fk_script_runs_script_runs_parent_run_id",
                        column: x => x.parent_run_id,
                        principalSchema: "controlplane",
                        principalTable: "script_runs",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "script_run_hosts",
                schema: "controlplane",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    script_run_id = table.Column<Guid>(type: "uuid", nullable: false),
                    host_id = table.Column<Guid>(type: "uuid", nullable: false),
                    hostname_snapshot = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    os_type_snapshot = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    is_canary = table.Column<bool>(type: "boolean", nullable: false),
                    execution_order = table.Column<int>(type: "integer", nullable: false),
                    status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    exit_code = table.Column<int>(type: "integer", nullable: true),
                    duration_ms = table.Column<long>(type: "bigint", nullable: true),
                    agent_job_id = table.Column<Guid>(type: "uuid", nullable: false),
                    stdout = table.Column<string>(type: "text", nullable: true),
                    stderr = table.Column<string>(type: "text", nullable: true),
                    stdout_truncated = table.Column<bool>(type: "boolean", nullable: false),
                    stderr_truncated = table.Column<bool>(type: "boolean", nullable: false),
                    stdout_total_bytes = table.Column<long>(type: "bigint", nullable: false),
                    stderr_total_bytes = table.Column<long>(type: "bigint", nullable: false),
                    log_archive_status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    log_archive_provider = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    stdout_archive_key = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    stderr_archive_key = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    stdout_archive_sha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    stderr_archive_sha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    stdout_archive_bytes = table.Column<long>(type: "bigint", nullable: false),
                    stderr_archive_bytes = table.Column<long>(type: "bigint", nullable: false),
                    log_archive_error = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    post_scan_triggered = table.Column<bool>(type: "boolean", nullable: false),
                    post_scan_run_id = table.Column<Guid>(type: "uuid", nullable: true),
                    error_message = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    last_heartbeat_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    completed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_script_run_hosts", x => x.id);
                    table.ForeignKey(
                        name: "fk_script_run_hosts_hosts_host_id",
                        column: x => x.host_id,
                        principalSchema: "controlplane",
                        principalTable: "hosts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_script_run_hosts_script_runs_script_run_id",
                        column: x => x.script_run_id,
                        principalSchema: "controlplane",
                        principalTable: "script_runs",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_script_run_hosts_host_id",
                schema: "controlplane",
                table: "script_run_hosts",
                column: "host_id");

            migrationBuilder.CreateIndex(
                name: "ix_script_run_hosts_script_run_id_host_id",
                schema: "controlplane",
                table: "script_run_hosts",
                columns: new[] { "script_run_id", "host_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_script_run_hosts_script_run_id_status",
                schema: "controlplane",
                table: "script_run_hosts",
                columns: new[] { "script_run_id", "status" });

            migrationBuilder.CreateIndex(
                name: "ix_script_runs_parent_run_id",
                schema: "controlplane",
                table: "script_runs",
                column: "parent_run_id");

            migrationBuilder.CreateIndex(
                name: "ix_script_runs_script_sha256",
                schema: "controlplane",
                table: "script_runs",
                column: "script_sha256");

            migrationBuilder.CreateIndex(
                name: "ix_script_runs_status_created_at",
                schema: "controlplane",
                table: "script_runs",
                columns: new[] { "status", "created_at" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "script_run_hosts",
                schema: "controlplane");

            migrationBuilder.DropTable(
                name: "script_runs",
                schema: "controlplane");
        }
    }
}
