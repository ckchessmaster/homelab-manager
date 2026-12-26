using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ControlPlane.Api.Migrations
{
    /// <inheritdoc />
    public partial class RemoveSqliteStandbyAndAddCloudflare : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "cloudflare_config",
                schema: "controlplane",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false),
                    encrypted_api_token = table.Column<string>(type: "text", nullable: false),
                    sync_interval_minutes = table.Column<int>(type: "integer", nullable: false, defaultValue: 60),
                    last_token_check_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    token_scopes_json = table.Column<string>(type: "text", nullable: true),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_cloudflare_config", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "cloudflare_zones",
                schema: "controlplane",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    zone_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    status = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    plan_name = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                    enabled = table.Column<bool>(type: "boolean", nullable: false),
                    expected_target_ips_json = table.Column<string>(type: "text", nullable: true),
                    expected_exposure_overrides_json = table.Column<string>(type: "text", nullable: true),
                    ssl_mode = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                    cert_expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    edge_metrics_json = table.Column<string>(type: "text", nullable: true),
                    last_synced_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_sync_error = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_cloudflare_zones", x => x.id);
                    table.UniqueConstraint("ak_cloudflare_zones_zone_id", x => x.zone_id);
                });

            migrationBuilder.CreateTable(
                name: "cloudflare_snapshots",
                schema: "controlplane",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    zone_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    trigger = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    initiated_by = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    captured_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    records_json = table.Column<string>(type: "text", nullable: false),
                    zone_state_json = table.Column<string>(type: "text", nullable: false),
                    edge_metrics_json = table.Column<string>(type: "text", nullable: true),
                    record_count = table.Column<int>(type: "integer", nullable: false),
                    content_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_cloudflare_snapshots", x => x.id);
                    table.ForeignKey(
                        name: "fk_cloudflare_snapshots_cloudflare_zones_zone_id",
                        column: x => x.zone_id,
                        principalSchema: "controlplane",
                        principalTable: "cloudflare_zones",
                        principalColumn: "zone_id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_cloudflare_snapshots_zone_id_captured_at",
                schema: "controlplane",
                table: "cloudflare_snapshots",
                columns: new[] { "zone_id", "captured_at" },
                descending: new[] { false, true });

            migrationBuilder.CreateIndex(
                name: "ix_cloudflare_zones_name",
                schema: "controlplane",
                table: "cloudflare_zones",
                column: "name");

            migrationBuilder.CreateIndex(
                name: "ix_cloudflare_zones_zone_id",
                schema: "controlplane",
                table: "cloudflare_zones",
                column: "zone_id",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "cloudflare_config",
                schema: "controlplane");

            migrationBuilder.DropTable(
                name: "cloudflare_snapshots",
                schema: "controlplane");

            migrationBuilder.DropTable(
                name: "cloudflare_zones",
                schema: "controlplane");
        }
    }
}
