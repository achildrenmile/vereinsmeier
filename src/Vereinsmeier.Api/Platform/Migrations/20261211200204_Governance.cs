using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vereinsmeier.Api.Platform.Migrations
{
    /// <inheritdoc />
    public partial class Governance : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<List<Guid>>(
                name: "cash_entry_ids",
                table: "resolutions",
                type: "uuid[]",
                nullable: false,
                defaultValueSql: "'{}'::uuid[]");

            migrationBuilder.AddColumn<Guid>(
                name: "circular_id",
                table: "resolutions",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<List<Guid>>(
                name: "conflicted_member_ids",
                table: "resolutions",
                type: "uuid[]",
                nullable: false,
                defaultValueSql: "'{}'::uuid[]");

            migrationBuilder.AddColumn<List<Guid>>(
                name: "member_ids",
                table: "resolutions",
                type: "uuid[]",
                nullable: false,
                defaultValueSql: "'{}'::uuid[]");

            migrationBuilder.AddColumn<bool>(
                name: "requires_all_praesidium",
                table: "resolutions",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "circular_resolutions",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    title = table.Column<string>(type: "text", nullable: false),
                    text = table.Column<string>(type: "text", nullable: false),
                    started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    started_by = table.Column<string>(type: "text", nullable: false),
                    started_by_member_id = table.Column<Guid>(type: "uuid", nullable: false),
                    deadline = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    requires_all_praesidium = table.Column<bool>(type: "boolean", nullable: false),
                    praesidium_member_ids = table.Column<List<Guid>>(type: "uuid[]", nullable: false),
                    conflicted_member_ids = table.Column<List<Guid>>(type: "uuid[]", nullable: false),
                    member_ids = table.Column<List<Guid>>(type: "uuid[]", nullable: false),
                    cash_entry_ids = table.Column<List<Guid>>(type: "uuid[]", nullable: false),
                    status = table.Column<string>(type: "text", nullable: false),
                    closed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    failure_reason = table.Column<string>(type: "text", nullable: true),
                    resolution_id = table.Column<Guid>(type: "uuid", nullable: true),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_circular_resolutions", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "circular_votes",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    circular_id = table.Column<Guid>(type: "uuid", nullable: false),
                    member_id = table.Column<Guid>(type: "uuid", nullable: false),
                    choice = table.Column<string>(type: "text", nullable: false),
                    at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    actor = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_circular_votes", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_circular_resolutions_status",
                table: "circular_resolutions",
                column: "status");

            migrationBuilder.CreateIndex(
                name: "ix_circular_votes_circular_id_member_id",
                table: "circular_votes",
                columns: new[] { "circular_id", "member_id" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "circular_resolutions");

            migrationBuilder.DropTable(
                name: "circular_votes");

            migrationBuilder.DropColumn(
                name: "cash_entry_ids",
                table: "resolutions");

            migrationBuilder.DropColumn(
                name: "circular_id",
                table: "resolutions");

            migrationBuilder.DropColumn(
                name: "conflicted_member_ids",
                table: "resolutions");

            migrationBuilder.DropColumn(
                name: "member_ids",
                table: "resolutions");

            migrationBuilder.DropColumn(
                name: "requires_all_praesidium",
                table: "resolutions");
        }
    }
}
