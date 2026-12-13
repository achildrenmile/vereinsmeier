using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vereinsmeier.Api.Platform.Migrations
{
    /// <inheritdoc />
    public partial class ArrearsAndEndings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<List<Guid>>(
                name: "present_member_ids",
                table: "resolutions",
                type: "uuid[]",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "quorum_note",
                table: "resolutions",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<List<Guid>>(
                name: "invited_member_ids",
                table: "meetings",
                type: "uuid[]",
                nullable: true);

            migrationBuilder.AddColumn<List<Guid>>(
                name: "invited_otherwise_ids",
                table: "meetings",
                type: "uuid[]",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "arrears_reported_at",
                table: "fee_claims",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "unreached_reported_at",
                table: "fee_claims",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "statutes",
                table: "club_settings",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.CreateTable(
                name: "ending_reasons",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    ending_id = table.Column<Guid>(type: "uuid", nullable: false),
                    text = table.Column<string>(type: "text", nullable: false),
                    written_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    written_by = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_ending_reasons", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "fee_reminders",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    claim_id = table.Column<Guid>(type: "uuid", nullable: false),
                    level = table.Column<int>(type: "integer", nullable: false),
                    label = table.Column<string>(type: "text", nullable: false),
                    sent_on = table.Column<DateOnly>(type: "date", nullable: false),
                    by_letter = table.Column<bool>(type: "boolean", nullable: false),
                    recorded_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    recorded_by = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_fee_reminders", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "meeting_agenda_claims",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    meeting_id = table.Column<Guid>(type: "uuid", nullable: false),
                    item = table.Column<int>(type: "integer", nullable: false),
                    claim_id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_meeting_agenda_claims", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "membership_endings",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    member_id = table.Column<Guid>(type: "uuid", nullable: false),
                    reason = table.Column<string>(type: "text", nullable: false),
                    resolution_id = table.Column<Guid>(type: "uuid", nullable: false),
                    meeting_on = table.Column<DateOnly>(type: "date", nullable: false),
                    recorded_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    recorded_by = table.Column<string>(type: "text", nullable: false),
                    informed_on = table.Column<DateOnly>(type: "date", nullable: true),
                    informed_by = table.Column<string>(type: "text", nullable: true),
                    informed_recorded_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    informed_recorded_by = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_membership_endings", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_ending_reasons_ending_id",
                table: "ending_reasons",
                column: "ending_id");

            migrationBuilder.CreateIndex(
                name: "ix_fee_reminders_claim_id",
                table: "fee_reminders",
                column: "claim_id");

            migrationBuilder.CreateIndex(
                name: "ix_meeting_agenda_claims_claim_id",
                table: "meeting_agenda_claims",
                column: "claim_id");

            migrationBuilder.CreateIndex(
                name: "ix_meeting_agenda_claims_meeting_id",
                table: "meeting_agenda_claims",
                column: "meeting_id");

            migrationBuilder.CreateIndex(
                name: "ix_membership_endings_member_id",
                table: "membership_endings",
                column: "member_id");

            migrationBuilder.CreateIndex(
                name: "ix_membership_endings_resolution_id",
                table: "membership_endings",
                column: "resolution_id");

            // Only the latest reminder of a claim was stored so far; the earlier ones are not invented.
            migrationBuilder.Sql("""
                INSERT INTO fee_reminders (id, claim_id, level, label, sent_on, by_letter, recorded_at, recorded_by)
                SELECT gen_random_uuid(), id, dunning_level, 'Erinnerung Stufe ' || dunning_level, last_dunning_on, false, now(), 'system'
                FROM fee_claims WHERE dunning_level > 0 AND last_dunning_on IS NOT NULL;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ending_reasons");

            migrationBuilder.DropTable(
                name: "fee_reminders");

            migrationBuilder.DropTable(
                name: "meeting_agenda_claims");

            migrationBuilder.DropTable(
                name: "membership_endings");

            migrationBuilder.DropColumn(
                name: "present_member_ids",
                table: "resolutions");

            migrationBuilder.DropColumn(
                name: "quorum_note",
                table: "resolutions");

            migrationBuilder.DropColumn(
                name: "invited_member_ids",
                table: "meetings");

            migrationBuilder.DropColumn(
                name: "invited_otherwise_ids",
                table: "meetings");

            migrationBuilder.DropColumn(
                name: "arrears_reported_at",
                table: "fee_claims");

            migrationBuilder.DropColumn(
                name: "unreached_reported_at",
                table: "fee_claims");

            migrationBuilder.DropColumn(
                name: "statutes",
                table: "club_settings");
        }
    }
}
