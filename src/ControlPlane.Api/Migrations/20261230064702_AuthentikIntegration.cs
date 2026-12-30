using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace ControlPlane.Api.Migrations
{
    /// <inheritdoc />
    public partial class AuthentikIntegration : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "authentik_config",
                schema: "controlplane",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false),
                    base_url = table.Column<string>(type: "text", nullable: false),
                    issuer_url_template = table.Column<string>(type: "text", nullable: false),
                    allow_self_signed_cert = table.Column<bool>(type: "boolean", nullable: false),
                    allow_wildcard_redirect_uris = table.Column<bool>(type: "boolean", nullable: false),
                    read_token_encrypted = table.Column<string>(type: "text", nullable: false),
                    write_token_encrypted = table.Column<string>(type: "text", nullable: true),
                    default_auth_flow_id = table.Column<string>(type: "text", nullable: true),
                    default_inval_flow_id = table.Column<string>(type: "text", nullable: true),
                    default_signing_key_id = table.Column<string>(type: "text", nullable: true),
                    default_scope_mappings_json = table.Column<string>(type: "text", nullable: false, defaultValue: "[]"),
                    sync_interval_minutes = table.Column<int>(type: "integer", nullable: false, defaultValue: 60),
                    cert_warn_days = table.Column<int>(type: "integer", nullable: false, defaultValue: 30),
                    cert_critical_days = table.Column<int>(type: "integer", nullable: false, defaultValue: 7),
                    failed_login_threshold = table.Column<int>(type: "integer", nullable: false, defaultValue: 25),
                    last_read_token_check_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_write_token_check_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_authentik_config", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "authentik_drift_rules",
                schema: "controlplane",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    rule_type = table.Column<string>(type: "text", nullable: false),
                    match_pattern = table.Column<string>(type: "text", nullable: false),
                    reason = table.Column<string>(type: "text", nullable: true),
                    created_by = table.Column<string>(type: "text", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_authentik_drift_rules", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "authentik_snapshots",
                schema: "controlplane",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    captured_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    trigger = table.Column<string>(type: "text", nullable: false, defaultValue: "scheduled"),
                    initiated_by = table.Column<string>(type: "text", nullable: true),
                    status = table.Column<string>(type: "text", nullable: false),
                    error_message = table.Column<string>(type: "text", nullable: true),
                    app_count = table.Column<int>(type: "integer", nullable: false),
                    provider_count = table.Column<int>(type: "integer", nullable: false),
                    outpost_summary_json = table.Column<string>(type: "text", nullable: false, defaultValue: "[]"),
                    cert_summary_json = table.Column<string>(type: "text", nullable: false, defaultValue: "[]"),
                    event_metrics_json = table.Column<string>(type: "text", nullable: false, defaultValue: "{}")
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_authentik_snapshots", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "network_drift_findings",
                schema: "controlplane",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    source = table.Column<string>(type: "text", nullable: false),
                    category = table.Column<string>(type: "text", nullable: false),
                    severity = table.Column<string>(type: "text", nullable: false),
                    hostname = table.Column<string>(type: "text", nullable: true),
                    zone_id = table.Column<string>(type: "text", nullable: true),
                    zone_name = table.Column<string>(type: "text", nullable: true),
                    app_slug = table.Column<string>(type: "text", nullable: true),
                    provider_pk = table.Column<string>(type: "text", nullable: true),
                    record_type = table.Column<string>(type: "text", nullable: true),
                    current_target = table.Column<string>(type: "text", nullable: true),
                    expected_target = table.Column<string>(type: "text", nullable: true),
                    proxied = table.Column<bool>(type: "boolean", nullable: true),
                    evidence = table.Column<string>(type: "text", nullable: false),
                    recommendation = table.Column<string>(type: "text", nullable: false),
                    first_seen_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    last_seen_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_network_drift_findings", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "authentik_apps_cache",
                schema: "controlplane",
                columns: table => new
                {
                    app_slug = table.Column<string>(type: "text", nullable: false),
                    app_pk = table.Column<string>(type: "text", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    launch_url = table.Column<string>(type: "text", nullable: true),
                    description = table.Column<string>(type: "text", nullable: true),
                    icon_url = table.Column<string>(type: "text", nullable: true),
                    provider_pk = table.Column<string>(type: "text", nullable: true),
                    provider_type = table.Column<string>(type: "text", nullable: true),
                    client_id = table.Column<string>(type: "text", nullable: true),
                    client_type = table.Column<string>(type: "text", nullable: true),
                    redirect_uris_json = table.Column<string>(type: "text", nullable: false, defaultValue: "[]"),
                    signing_key_name = table.Column<string>(type: "text", nullable: true),
                    scope_names_json = table.Column<string>(type: "text", nullable: false, defaultValue: "[]"),
                    bound_groups_json = table.Column<string>(type: "text", nullable: false, defaultValue: "[]"),
                    is_protected = table.Column<bool>(type: "boolean", nullable: false),
                    snapshot_id = table.Column<long>(type: "bigint", nullable: true),
                    synced_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_authentik_apps_cache", x => x.app_slug);
                    table.ForeignKey(
                        name: "fk_authentik_apps_cache_authentik_snapshots_snapshot_id",
                        column: x => x.snapshot_id,
                        principalSchema: "controlplane",
                        principalTable: "authentik_snapshots",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateIndex(
                name: "ix_authentik_apps_cache_snapshot_id",
                schema: "controlplane",
                table: "authentik_apps_cache",
                column: "snapshot_id");

            migrationBuilder.CreateIndex(
                name: "ix_authentik_drift_rules_rule_type_match_pattern",
                schema: "controlplane",
                table: "authentik_drift_rules",
                columns: new[] { "rule_type", "match_pattern" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_network_drift_findings_source_severity",
                schema: "controlplane",
                table: "network_drift_findings",
                columns: new[] { "source", "severity" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "authentik_apps_cache",
                schema: "controlplane");

            migrationBuilder.DropTable(
                name: "authentik_config",
                schema: "controlplane");

            migrationBuilder.DropTable(
                name: "authentik_drift_rules",
                schema: "controlplane");

            migrationBuilder.DropTable(
                name: "network_drift_findings",
                schema: "controlplane");

            migrationBuilder.DropTable(
                name: "authentik_snapshots",
                schema: "controlplane");
        }
    }
}
