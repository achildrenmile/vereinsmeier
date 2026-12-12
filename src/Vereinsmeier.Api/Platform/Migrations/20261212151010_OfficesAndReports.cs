using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vereinsmeier.Api.Platform.Migrations
{
    /// <inheritdoc />
    public partial class OfficesAndReports : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "offices",
                table: "club_settings",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<List<Guid>>(
                name: "chair_member_ids",
                table: "circular_resolutions",
                type: "uuid[]",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "authority_reports",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "text", nullable: false),
                    status = table.Column<string>(type: "text", nullable: false),
                    office_term_id = table.Column<Guid>(type: "uuid", nullable: true),
                    resolution_id = table.Column<Guid>(type: "uuid", nullable: true),
                    function = table.Column<string>(type: "text", nullable: true),
                    person_name = table.Column<string>(type: "text", nullable: true),
                    event_on = table.Column<DateOnly>(type: "date", nullable: false),
                    effective_on = table.Column<DateOnly>(type: "date", nullable: true),
                    due_on = table.Column<DateOnly>(type: "date", nullable: true),
                    birth_place = table.Column<string>(type: "text", nullable: true),
                    birth_date = table.Column<DateOnly>(type: "date", nullable: true),
                    address = table.Column<string>(type: "text", nullable: true),
                    details_saved_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    reported_on = table.Column<DateOnly>(type: "date", nullable: true),
                    channel = table.Column<string>(type: "text", nullable: true),
                    confirmation = table.Column<string>(type: "text", nullable: true),
                    no_report_reason = table.Column<string>(type: "text", nullable: true),
                    statutes_usable_from = table.Column<DateOnly>(type: "date", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<string>(type: "text", nullable: false),
                    closed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    closed_by = table.Column<string>(type: "text", nullable: true),
                    first_reminder_sent_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    second_reminder_sent_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_authority_reports", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "club_service_addresses",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    address = table.Column<string>(type: "text", nullable: false),
                    valid_from = table.Column<DateOnly>(type: "date", nullable: true),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_by = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_club_service_addresses", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "office_terms",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    member_id = table.Column<Guid>(type: "uuid", nullable: false),
                    function = table.Column<string>(type: "text", nullable: false),
                    appointment = table.Column<string>(type: "text", nullable: false),
                    appointed_on = table.Column<DateOnly>(type: "date", nullable: false),
                    resolution_id = table.Column<Guid>(type: "uuid", nullable: true),
                    recorded_later = table.Column<bool>(type: "boolean", nullable: false),
                    starts_on = table.Column<DateOnly>(type: "date", nullable: false),
                    planned_end = table.Column<DateOnly>(type: "date", nullable: false),
                    confirmed_on = table.Column<DateOnly>(type: "date", nullable: true),
                    confirmation_resolution_id = table.Column<Guid>(type: "uuid", nullable: true),
                    resignation_received_on = table.Column<DateOnly>(type: "date", nullable: true),
                    ended_on = table.Column<DateOnly>(type: "date", nullable: true),
                    end_reason = table.Column<string>(type: "text", nullable: true),
                    end_resolution_id = table.Column<Guid>(type: "uuid", nullable: true),
                    end_note = table.Column<string>(type: "text", nullable: true),
                    ended_when_recorded = table.Column<bool>(type: "boolean", nullable: false),
                    recorded_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    recorded_by = table.Column<string>(type: "text", nullable: false),
                    end_recorded_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_change = table.Column<string>(type: "text", nullable: true),
                    changed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    changed_by = table.Column<string>(type: "text", nullable: true),
                    reminder_sent_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    confirmation_reminder_sent_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    role_granted_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    role_granted_by = table.Column<string>(type: "text", nullable: true),
                    role_withdrawn_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    role_withdrawn_by = table.Column<string>(type: "text", nullable: true),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_office_terms", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_authority_reports_office_term_id_kind",
                table: "authority_reports",
                columns: new[] { "office_term_id", "kind" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_authority_reports_resolution_id",
                table: "authority_reports",
                column: "resolution_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_authority_reports_status",
                table: "authority_reports",
                column: "status");

            migrationBuilder.CreateIndex(
                name: "ix_office_terms_member_id",
                table: "office_terms",
                column: "member_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "authority_reports");

            migrationBuilder.DropTable(
                name: "club_service_addresses");

            migrationBuilder.DropTable(
                name: "office_terms");

            migrationBuilder.DropColumn(
                name: "offices",
                table: "club_settings");

            migrationBuilder.DropColumn(
                name: "chair_member_ids",
                table: "circular_resolutions");
        }
    }
}
