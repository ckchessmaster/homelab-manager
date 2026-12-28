using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ControlPlane.Api.Migrations
{
    /// <inheritdoc />
    public partial class AddSbomCollectionStatus : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "agent_sbom_last_collect_attempt_at",
                schema: "controlplane",
                table: "hosts",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "agent_sbom_last_collect_error",
                schema: "controlplane",
                table: "hosts",
                type: "character varying(512)",
                maxLength: 512,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "agent_sbom_last_collect_status",
                schema: "controlplane",
                table: "hosts",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "agent_sbom_last_collect_attempt_at",
                schema: "controlplane",
                table: "hosts");

            migrationBuilder.DropColumn(
                name: "agent_sbom_last_collect_error",
                schema: "controlplane",
                table: "hosts");

            migrationBuilder.DropColumn(
                name: "agent_sbom_last_collect_status",
                schema: "controlplane",
                table: "hosts");
        }
    }
}
