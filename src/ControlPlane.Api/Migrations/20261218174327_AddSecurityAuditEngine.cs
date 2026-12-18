using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ControlPlane.Api.Migrations
{
    /// <inheritdoc />
    public partial class AddSecurityAuditEngine : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "notify_security_alerts",
                schema: "controlplane",
                table: "push_subscriptions",
                type: "boolean",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "agent_last_security_scan_at",
                schema: "controlplane",
                table: "hosts",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "os_codename",
                schema: "controlplane",
                table: "hosts",
                type: "character varying(50)",
                maxLength: 50,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "os_distro",
                schema: "controlplane",
                table: "hosts",
                type: "character varying(50)",
                maxLength: 50,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "os_version",
                schema: "controlplane",
                table: "hosts",
                type: "character varying(50)",
                maxLength: 50,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "security_packages_count",
                schema: "controlplane",
                table: "hosts",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "security_packages_json",
                schema: "controlplane",
                table: "hosts",
                type: "text",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "security_findings",
                schema: "controlplane",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    scan_run_id = table.Column<Guid>(type: "uuid", nullable: true),
                    asset_type = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    asset_id = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    asset_name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    severity = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    cvss_score = table.Column<double>(type: "double precision", nullable: true),
                    cve_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    advisory_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    title = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    package_name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    installed_version = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    fixed_version = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    fix_available = table.Column<bool>(type: "boolean", nullable: false),
                    status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    source = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    fingerprint = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    is_new = table.Column<bool>(type: "boolean", nullable: false),
                    first_detected_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    last_seen_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    resolved_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    metadata_json = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_security_findings", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "security_scan_runs",
                schema: "controlplane",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    completed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    triggered_by = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    scope = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    hosts_scanned = table.Column<int>(type: "integer", nullable: false),
                    workloads_scanned = table.Column<int>(type: "integer", nullable: false),
                    appliances_scanned = table.Column<int>(type: "integer", nullable: false),
                    findings_new = table.Column<int>(type: "integer", nullable: false),
                    findings_total = table.Column<int>(type: "integer", nullable: false),
                    duration_seconds = table.Column<double>(type: "double precision", nullable: true),
                    error = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_security_scan_runs", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_security_findings_asset_type_asset_id",
                schema: "controlplane",
                table: "security_findings",
                columns: new[] { "asset_type", "asset_id" });

            migrationBuilder.CreateIndex(
                name: "ix_security_findings_fingerprint",
                schema: "controlplane",
                table: "security_findings",
                column: "fingerprint");

            migrationBuilder.CreateIndex(
                name: "ix_security_findings_severity",
                schema: "controlplane",
                table: "security_findings",
                column: "severity");

            migrationBuilder.CreateIndex(
                name: "ix_security_findings_status",
                schema: "controlplane",
                table: "security_findings",
                column: "status");

            migrationBuilder.CreateIndex(
                name: "ix_security_scan_runs_started_at",
                schema: "controlplane",
                table: "security_scan_runs",
                column: "started_at");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "security_findings",
                schema: "controlplane");

            migrationBuilder.DropTable(
                name: "security_scan_runs",
                schema: "controlplane");

            migrationBuilder.DropColumn(
                name: "notify_security_alerts",
                schema: "controlplane",
                table: "push_subscriptions");

            migrationBuilder.DropColumn(
                name: "agent_last_security_scan_at",
                schema: "controlplane",
                table: "hosts");

            migrationBuilder.DropColumn(
                name: "os_codename",
                schema: "controlplane",
                table: "hosts");

            migrationBuilder.DropColumn(
                name: "os_distro",
                schema: "controlplane",
                table: "hosts");

            migrationBuilder.DropColumn(
                name: "os_version",
                schema: "controlplane",
                table: "hosts");

            migrationBuilder.DropColumn(
                name: "security_packages_count",
                schema: "controlplane",
                table: "hosts");

            migrationBuilder.DropColumn(
                name: "security_packages_json",
                schema: "controlplane",
                table: "hosts");
        }
    }
}
