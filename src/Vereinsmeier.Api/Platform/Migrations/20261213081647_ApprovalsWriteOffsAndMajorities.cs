using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vereinsmeier.Api.Platform.Migrations
{
    /// <inheritdoc />
    public partial class ApprovalsWriteOffsAndMajorities : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "notified_by_letter",
                table: "fee_claims",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "kind",
                table: "resolutions",
                type: "text",
                nullable: false,
                defaultValue: "Ordinary");

            migrationBuilder.AddColumn<string>(
                name: "required_majority",
                table: "resolutions",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "without_meeting_reason",
                table: "resolutions",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "check_reminder_for",
                table: "inventory_items",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "approval_round",
                table: "cash_entries",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "category_changed_by_account",
                table: "cash_entries",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "category_changed_by_function",
                table: "cash_entries",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "category_changed_by_member_id",
                table: "cash_entries",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "created_by_account",
                table: "cash_entries",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "created_by_function",
                table: "cash_entries",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "created_by_member_id",
                table: "cash_entries",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "review_pending",
                table: "cash_entries",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "claim_write_offs",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    claim_id = table.Column<Guid>(type: "uuid", nullable: false),
                    amount = table.Column<decimal>(type: "numeric(10,2)", precision: 10, scale: 2, nullable: false),
                    reason = table.Column<string>(type: "text", nullable: false),
                    resolution_id = table.Column<Guid>(type: "uuid", nullable: true),
                    at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    by = table.Column<string>(type: "text", nullable: false),
                    by_account = table.Column<string>(type: "text", nullable: true),
                    by_member_id = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_claim_write_offs", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "dunning_pauses",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    member_id = table.Column<Guid>(type: "uuid", nullable: false),
                    starts_on = table.Column<DateOnly>(type: "date", nullable: false),
                    until = table.Column<DateOnly>(type: "date", nullable: true),
                    reason = table.Column<string>(type: "text", nullable: false),
                    started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    started_by = table.Column<string>(type: "text", nullable: false),
                    ended_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ended_by = table.Column<string>(type: "text", nullable: true),
                    end_reason = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_dunning_pauses", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "expense_approvals",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    entry_id = table.Column<Guid>(type: "uuid", nullable: false),
                    round = table.Column<int>(type: "integer", nullable: false),
                    function = table.Column<string>(type: "text", nullable: false),
                    member_id = table.Column<Guid>(type: "uuid", nullable: false),
                    account = table.Column<string>(type: "text", nullable: false),
                    by = table.Column<string>(type: "text", nullable: false),
                    at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_expense_approvals", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "member_fee_changes",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    member_id = table.Column<Guid>(type: "uuid", nullable: false),
                    from_category = table.Column<string>(type: "text", nullable: false),
                    to_category = table.Column<string>(type: "text", nullable: false),
                    from_proof_until = table.Column<DateOnly>(type: "date", nullable: true),
                    to_proof_until = table.Column<DateOnly>(type: "date", nullable: true),
                    reason = table.Column<string>(type: "text", nullable: false),
                    recorded_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    recorded_by = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_member_fee_changes", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_claim_write_offs_claim_id",
                table: "claim_write_offs",
                column: "claim_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_dunning_pauses_member_id",
                table: "dunning_pauses",
                column: "member_id");

            migrationBuilder.CreateIndex(
                name: "ix_expense_approvals_entry_id_round_account",
                table: "expense_approvals",
                columns: new[] { "entry_id", "round", "account" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_member_fee_changes_member_id",
                table: "member_fee_changes",
                column: "member_id");

            // Nothing in the app could set the old flag; one set by hand in the database goes on as a pause of the member.
            migrationBuilder.Sql("""
                INSERT INTO dunning_pauses (id, member_id, starts_on, reason, started_at, started_by)
                SELECT gen_random_uuid(), member_id, CURRENT_DATE, 'Aus der früheren Sperre an der Forderung übernommen', now(), 'migration'
                FROM fee_claims WHERE dunning_paused GROUP BY member_id;
                """);

            migrationBuilder.DropColumn(
                name: "dunning_paused",
                table: "fee_claims");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "claim_write_offs");

            migrationBuilder.DropTable(
                name: "dunning_pauses");

            migrationBuilder.DropTable(
                name: "expense_approvals");

            migrationBuilder.DropTable(
                name: "member_fee_changes");

            migrationBuilder.DropColumn(
                name: "kind",
                table: "resolutions");

            migrationBuilder.DropColumn(
                name: "required_majority",
                table: "resolutions");

            migrationBuilder.DropColumn(
                name: "without_meeting_reason",
                table: "resolutions");

            migrationBuilder.DropColumn(
                name: "check_reminder_for",
                table: "inventory_items");

            migrationBuilder.DropColumn(
                name: "approval_round",
                table: "cash_entries");

            migrationBuilder.DropColumn(
                name: "category_changed_by_account",
                table: "cash_entries");

            migrationBuilder.DropColumn(
                name: "category_changed_by_function",
                table: "cash_entries");

            migrationBuilder.DropColumn(
                name: "category_changed_by_member_id",
                table: "cash_entries");

            migrationBuilder.DropColumn(
                name: "created_by_account",
                table: "cash_entries");

            migrationBuilder.DropColumn(
                name: "created_by_function",
                table: "cash_entries");

            migrationBuilder.DropColumn(
                name: "created_by_member_id",
                table: "cash_entries");

            migrationBuilder.DropColumn(
                name: "review_pending",
                table: "cash_entries");

            migrationBuilder.DropColumn(
                name: "notified_by_letter",
                table: "fee_claims");

            migrationBuilder.AddColumn<bool>(
                name: "dunning_paused",
                table: "fee_claims",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }
    }
}
