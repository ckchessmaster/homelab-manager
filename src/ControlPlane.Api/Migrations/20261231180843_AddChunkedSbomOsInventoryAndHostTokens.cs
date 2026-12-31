using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ControlPlane.Api.Migrations
{
    /// <inheritdoc />
    public partial class AddChunkedSbomOsInventoryAndHostTokens : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "agent_auth_mismatch_detected",
                schema: "controlplane",
                table: "hosts",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "agent_defender_temp_exclusion_status",
                schema: "controlplane",
                table: "hosts",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "agent_last_http_auth_mode",
                schema: "controlplane",
                table: "hosts",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "agent_last_http_upload_at",
                schema: "controlplane",
                table: "hosts",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "agent_last_http_upload_error",
                schema: "controlplane",
                table: "hosts",
                type: "character varying(512)",
                maxLength: 512,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "agent_last_http_upload_status",
                schema: "controlplane",
                table: "hosts",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "agent_last_os_inventory_at",
                schema: "controlplane",
                table: "hosts",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "agent_last_os_inventory_count",
                schema: "controlplane",
                table: "hosts",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "agent_last_os_inventory_source",
                schema: "controlplane",
                table: "hosts",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "agent_last_sbom_overall_status",
                schema: "controlplane",
                table: "hosts",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "agent_last_sbom_run_id",
                schema: "controlplane",
                table: "hosts",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "agent_last_ws_auth_mode",
                schema: "controlplane",
                table: "hosts",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "agent_token_hash",
                schema: "controlplane",
                table: "hosts",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "agent_token_issued_at",
                schema: "controlplane",
                table: "hosts",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "agent_token_prefix",
                schema: "controlplane",
                table: "hosts",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "agent_token_revoked_at",
                schema: "controlplane",
                table: "hosts",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "host_os_inventory",
                schema: "controlplane",
                columns: table => new
                {
                    host_id = table.Column<Guid>(type: "uuid", nullable: false),
                    collected_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    received_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    sources_json = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    package_count = table.Column<int>(type: "integer", nullable: false),
                    os_distro = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    os_version = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    os_codename = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    payload_gzip = table.Column<byte[]>(type: "bytea", nullable: false),
                    sha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    warnings_json = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_host_os_inventory", x => x.host_id);
                    table.ForeignKey(
                        name: "fk_host_os_inventory_hosts_host_id",
                        column: x => x.host_id,
                        principalSchema: "controlplane",
                        principalTable: "hosts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "host_sbom_chunks",
                schema: "controlplane",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    host_id = table.Column<Guid>(type: "uuid", nullable: false),
                    run_id = table.Column<Guid>(type: "uuid", nullable: false),
                    chunk_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    root_path = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    completed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    duration_ms = table.Column<long>(type: "bigint", nullable: false),
                    compressed_bytes = table.Column<long>(type: "bigint", nullable: false),
                    uncompressed_bytes = table.Column<long>(type: "bigint", nullable: false),
                    component_count = table.Column<int>(type: "integer", nullable: false),
                    skipped_paths_count = table.Column<int>(type: "integer", nullable: false),
                    warning_count = table.Column<int>(type: "integer", nullable: false),
                    sample_warnings_json = table.Column<string>(type: "text", nullable: true),
                    error_summary = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    syft_version = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    dynamic_excludes_json = table.Column<string>(type: "text", nullable: true),
                    defender_exclusion_status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    content_gzip = table.Column<byte[]>(type: "bytea", nullable: true),
                    sha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    is_latest_for_chunk = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_host_sbom_chunks", x => x.id);
                    table.ForeignKey(
                        name: "fk_host_sbom_chunks_hosts_host_id",
                        column: x => x.host_id,
                        principalSchema: "controlplane",
                        principalTable: "hosts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_host_sbom_chunks_host_id_chunk_id",
                schema: "controlplane",
                table: "host_sbom_chunks",
                columns: new[] { "host_id", "chunk_id" });

            migrationBuilder.CreateIndex(
                name: "ix_host_sbom_chunks_host_id_run_id",
                schema: "controlplane",
                table: "host_sbom_chunks",
                columns: new[] { "host_id", "run_id" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "host_os_inventory",
                schema: "controlplane");

            migrationBuilder.DropTable(
                name: "host_sbom_chunks",
                schema: "controlplane");

            migrationBuilder.DropColumn(
                name: "agent_auth_mismatch_detected",
                schema: "controlplane",
                table: "hosts");

            migrationBuilder.DropColumn(
                name: "agent_defender_temp_exclusion_status",
                schema: "controlplane",
                table: "hosts");

            migrationBuilder.DropColumn(
                name: "agent_last_http_auth_mode",
                schema: "controlplane",
                table: "hosts");

            migrationBuilder.DropColumn(
                name: "agent_last_http_upload_at",
                schema: "controlplane",
                table: "hosts");

            migrationBuilder.DropColumn(
                name: "agent_last_http_upload_error",
                schema: "controlplane",
                table: "hosts");

            migrationBuilder.DropColumn(
                name: "agent_last_http_upload_status",
                schema: "controlplane",
                table: "hosts");

            migrationBuilder.DropColumn(
                name: "agent_last_os_inventory_at",
                schema: "controlplane",
                table: "hosts");

            migrationBuilder.DropColumn(
                name: "agent_last_os_inventory_count",
                schema: "controlplane",
                table: "hosts");

            migrationBuilder.DropColumn(
                name: "agent_last_os_inventory_source",
                schema: "controlplane",
                table: "hosts");

            migrationBuilder.DropColumn(
                name: "agent_last_sbom_overall_status",
                schema: "controlplane",
                table: "hosts");

            migrationBuilder.DropColumn(
                name: "agent_last_sbom_run_id",
                schema: "controlplane",
                table: "hosts");

            migrationBuilder.DropColumn(
                name: "agent_last_ws_auth_mode",
                schema: "controlplane",
                table: "hosts");

            migrationBuilder.DropColumn(
                name: "agent_token_hash",
                schema: "controlplane",
                table: "hosts");

            migrationBuilder.DropColumn(
                name: "agent_token_issued_at",
                schema: "controlplane",
                table: "hosts");

            migrationBuilder.DropColumn(
                name: "agent_token_prefix",
                schema: "controlplane",
                table: "hosts");

            migrationBuilder.DropColumn(
                name: "agent_token_revoked_at",
                schema: "controlplane",
                table: "hosts");
        }
    }
}
