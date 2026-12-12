using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vereinsmeier.Api.Platform.Migrations
{
    /// <inheritdoc />
    public partial class MemberTypesAndAuditorTerms : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "recorded_at",
                table: "member_type_changes",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "auditors",
                table: "club_settings",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "member_types",
                table: "club_settings",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.CreateTable(
                name: "auditor_terms",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    member_id = table.Column<Guid>(type: "uuid", nullable: true),
                    name = table.Column<string>(type: "text", nullable: true),
                    email = table.Column<string>(type: "text", nullable: true),
                    appointment = table.Column<string>(type: "text", nullable: false),
                    appointed_on = table.Column<DateOnly>(type: "date", nullable: false),
                    resolution_id = table.Column<Guid>(type: "uuid", nullable: true),
                    recorded_later = table.Column<bool>(type: "boolean", nullable: false),
                    starts_on = table.Column<DateOnly>(type: "date", nullable: false),
                    planned_end = table.Column<DateOnly>(type: "date", nullable: false),
                    first_fiscal_year = table.Column<int>(type: "integer", nullable: false),
                    last_fiscal_year = table.Column<int>(type: "integer", nullable: false),
                    ended_on = table.Column<DateOnly>(type: "date", nullable: true),
                    end_note = table.Column<string>(type: "text", nullable: true),
                    recorded_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    recorded_by = table.Column<string>(type: "text", nullable: false),
                    reminder_sent_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    role_granted_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    role_granted_by = table.Column<string>(type: "text", nullable: true),
                    role_withdrawn_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    role_withdrawn_by = table.Column<string>(type: "text", nullable: true),
                    anonymised_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_auditor_terms", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_auditor_terms_email",
                table: "auditor_terms",
                column: "email");

            migrationBuilder.CreateIndex(
                name: "ix_auditor_terms_member_id",
                table: "auditor_terms",
                column: "member_id");

            migrationBuilder.CreateIndex(
                name: "ix_auditor_terms_resolution_id",
                table: "auditor_terms",
                column: "resolution_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "auditor_terms");

            migrationBuilder.DropColumn(
                name: "recorded_at",
                table: "member_type_changes");

            migrationBuilder.DropColumn(
                name: "auditors",
                table: "club_settings");

            migrationBuilder.DropColumn(
                name: "member_types",
                table: "club_settings");
        }
    }
}
