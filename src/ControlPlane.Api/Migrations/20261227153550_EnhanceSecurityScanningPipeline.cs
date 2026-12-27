using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ControlPlane.Api.Migrations
{
    /// <inheritdoc />
    public partial class EnhanceSecurityScanningPipeline : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "cvss_source",
                schema: "controlplane",
                table: "security_findings",
                type: "character varying(40)",
                maxLength: 40,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "enriched_at",
                schema: "controlplane",
                table: "security_findings",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "epss_percentile",
                schema: "controlplane",
                table: "security_findings",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "epss_score",
                schema: "controlplane",
                table: "security_findings",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "exposed_hostnames_json",
                schema: "controlplane",
                table: "security_findings",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "finding_type",
                schema: "controlplane",
                table: "security_findings",
                type: "character varying(30)",
                maxLength: 30,
                nullable: false,
                defaultValue: "vulnerability");

            migrationBuilder.AddColumn<bool>(
                name: "is_internet_facing",
                schema: "controlplane",
                table: "security_findings",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "is_kev",
                schema: "controlplane",
                table: "security_findings",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTime>(
                name: "kev_due_date",
                schema: "controlplane",
                table: "security_findings",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "risk_score",
                schema: "controlplane",
                table: "security_findings",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<Guid>(
                name: "suppressed_by_rule_id",
                schema: "controlplane",
                table: "security_findings",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "suppression_reason",
                schema: "controlplane",
                table: "security_findings",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "agent_sbom_last_uploaded_at",
                schema: "controlplane",
                table: "hosts",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "agent_sbom_scan_enabled",
                schema: "controlplane",
                table: "hosts",
                type: "boolean",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<string>(
                name: "agent_syft_version",
                schema: "controlplane",
                table: "hosts",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "host_sboms",
                schema: "controlplane",
                columns: table => new
                {
                    host_id = table.Column<Guid>(type: "uuid", nullable: false),
                    format = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    generator = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    content_gzip = table.Column<byte[]>(type: "bytea", nullable: false),
                    uncompressed_bytes = table.Column<long>(type: "bigint", nullable: false),
                    package_count = table.Column<int>(type: "integer", nullable: false),
                    sha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    uploaded_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    last_scanned_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_host_sboms", x => x.host_id);
                    table.ForeignKey(
                        name: "fk_host_sboms_hosts_host_id",
                        column: x => x.host_id,
                        principalSchema: "controlplane",
                        principalTable: "hosts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "security_suppression_rules",
                schema: "controlplane",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    match_type = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    match_value = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    asset_id = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    created_by = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    is_active = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_security_suppression_rules", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_security_findings_cve_id",
                schema: "controlplane",
                table: "security_findings",
                column: "cve_id");

            migrationBuilder.CreateIndex(
                name: "ix_security_findings_finding_type",
                schema: "controlplane",
                table: "security_findings",
                column: "finding_type");

            migrationBuilder.CreateIndex(
                name: "ix_security_findings_is_internet_facing",
                schema: "controlplane",
                table: "security_findings",
                column: "is_internet_facing");

            migrationBuilder.CreateIndex(
                name: "ix_security_findings_status_is_kev_risk_score",
                schema: "controlplane",
                table: "security_findings",
                columns: new[] { "status", "is_kev", "risk_score" });

            migrationBuilder.CreateIndex(
                name: "ix_security_suppression_rules_is_active_match_type",
                schema: "controlplane",
                table: "security_suppression_rules",
                columns: new[] { "is_active", "match_type" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "host_sboms",
                schema: "controlplane");

            migrationBuilder.DropTable(
                name: "security_suppression_rules",
                schema: "controlplane");

            migrationBuilder.DropIndex(
                name: "ix_security_findings_cve_id",
                schema: "controlplane",
                table: "security_findings");

            migrationBuilder.DropIndex(
                name: "ix_security_findings_finding_type",
                schema: "controlplane",
                table: "security_findings");

            migrationBuilder.DropIndex(
                name: "ix_security_findings_is_internet_facing",
                schema: "controlplane",
                table: "security_findings");

            migrationBuilder.DropIndex(
                name: "ix_security_findings_status_is_kev_risk_score",
                schema: "controlplane",
                table: "security_findings");

            migrationBuilder.DropColumn(
                name: "cvss_source",
                schema: "controlplane",
                table: "security_findings");

            migrationBuilder.DropColumn(
                name: "enriched_at",
                schema: "controlplane",
                table: "security_findings");

            migrationBuilder.DropColumn(
                name: "epss_percentile",
                schema: "controlplane",
                table: "security_findings");

            migrationBuilder.DropColumn(
                name: "epss_score",
                schema: "controlplane",
                table: "security_findings");

            migrationBuilder.DropColumn(
                name: "exposed_hostnames_json",
                schema: "controlplane",
                table: "security_findings");

            migrationBuilder.DropColumn(
                name: "finding_type",
                schema: "controlplane",
                table: "security_findings");

            migrationBuilder.DropColumn(
                name: "is_internet_facing",
                schema: "controlplane",
                table: "security_findings");

            migrationBuilder.DropColumn(
                name: "is_kev",
                schema: "controlplane",
                table: "security_findings");

            migrationBuilder.DropColumn(
                name: "kev_due_date",
                schema: "controlplane",
                table: "security_findings");

            migrationBuilder.DropColumn(
                name: "risk_score",
                schema: "controlplane",
                table: "security_findings");

            migrationBuilder.DropColumn(
                name: "suppressed_by_rule_id",
                schema: "controlplane",
                table: "security_findings");

            migrationBuilder.DropColumn(
                name: "suppression_reason",
                schema: "controlplane",
                table: "security_findings");

            migrationBuilder.DropColumn(
                name: "agent_sbom_last_uploaded_at",
                schema: "controlplane",
                table: "hosts");

            migrationBuilder.DropColumn(
                name: "agent_sbom_scan_enabled",
                schema: "controlplane",
                table: "hosts");

            migrationBuilder.DropColumn(
                name: "agent_syft_version",
                schema: "controlplane",
                table: "hosts");
        }
    }
}
