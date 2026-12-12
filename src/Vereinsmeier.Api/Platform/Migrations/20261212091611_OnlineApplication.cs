using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vereinsmeier.Api.Platform.Migrations
{
    /// <inheritdoc />
    public partial class OnlineApplication : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_cash_entries_bank_transaction_id",
                table: "cash_entries");

            migrationBuilder.AddColumn<string>(
                name: "application",
                table: "club_settings",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "course",
                table: "club_settings",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<Guid>(
                name: "application_id",
                table: "cash_entries",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "matched_application_id",
                table: "bank_transactions",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "membership_applications",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    status = table.Column<string>(type: "text", nullable: false),
                    first_name = table.Column<string>(type: "text", nullable: false),
                    last_name = table.Column<string>(type: "text", nullable: false),
                    email = table.Column<string>(type: "text", nullable: false),
                    phone = table.Column<string>(type: "text", nullable: false),
                    call_sign = table.Column<string>(type: "text", nullable: true),
                    birth_date = table.Column<DateOnly>(type: "date", nullable: false),
                    street = table.Column<string>(type: "text", nullable: false),
                    postal_code = table.Column<string>(type: "text", nullable: false),
                    city = table.Column<string>(type: "text", nullable: false),
                    fee_category = table.Column<string>(type: "text", nullable: false),
                    proof_storage_key = table.Column<string>(type: "text", nullable: true),
                    proof_content_type = table.Column<string>(type: "text", nullable: true),
                    paper = table.Column<bool>(type: "boolean", nullable: false),
                    submitted_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    confirm_token_hash = table.Column<string>(type: "text", nullable: true),
                    confirmed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    guardian_name = table.Column<string>(type: "text", nullable: true),
                    guardian_email = table.Column<string>(type: "text", nullable: true),
                    guardian_token_hash = table.Column<string>(type: "text", nullable: true),
                    guardian_confirmed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    decided_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    decided_by = table.Column<string>(type: "text", nullable: true),
                    decided_by_email = table.Column<string>(type: "text", nullable: true),
                    framework_resolution = table.Column<string>(type: "text", nullable: true),
                    internal_note = table.Column<string>(type: "text", nullable: true),
                    member_type = table.Column<string>(type: "text", nullable: false),
                    exemption_proof_until = table.Column<DateOnly>(type: "date", nullable: true),
                    reference = table.Column<string>(type: "text", nullable: true),
                    fee_year = table.Column<int>(type: "integer", nullable: true),
                    membership_fee = table.Column<decimal>(type: "numeric(10,2)", precision: 10, scale: 2, nullable: false),
                    payment_mail_sent_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    payment_reminder_sent_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    membership_fee_paid_on = table.Column<DateOnly>(type: "date", nullable: true),
                    course_name = table.Column<string>(type: "text", nullable: true),
                    course_fee = table.Column<decimal>(type: "numeric(10,2)", precision: 10, scale: 2, nullable: false),
                    course_fee_reason = table.Column<string>(type: "text", nullable: true),
                    course_fee_paid_on = table.Column<DateOnly>(type: "date", nullable: true),
                    member_id = table.Column<Guid>(type: "uuid", nullable: true),
                    onboarding_reminder_sent_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_membership_applications", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "onboarding_items",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    member_id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "text", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    done_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    done_by = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_onboarding_items", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "application_persons",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    application_id = table.Column<Guid>(type: "uuid", nullable: false),
                    first_name = table.Column<string>(type: "text", nullable: false),
                    last_name = table.Column<string>(type: "text", nullable: false),
                    birth_date = table.Column<DateOnly>(type: "date", nullable: false),
                    email = table.Column<string>(type: "text", nullable: true),
                    phone = table.Column<string>(type: "text", nullable: true),
                    call_sign = table.Column<string>(type: "text", nullable: true),
                    member_id = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_application_persons", x => x.id);
                    table.ForeignKey(
                        name: "fk_application_persons_membership_applications_application_id",
                        column: x => x.application_id,
                        principalTable: "membership_applications",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "declarations",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    application_id = table.Column<Guid>(type: "uuid", nullable: true),
                    member_id = table.Column<Guid>(type: "uuid", nullable: true),
                    kind = table.Column<string>(type: "text", nullable: false),
                    text = table.Column<string>(type: "text", nullable: false),
                    text_version = table.Column<string>(type: "text", nullable: false),
                    given_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    revoked_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_declarations", x => x.id);
                    table.ForeignKey(
                        name: "fk_declarations_membership_applications_application_id",
                        column: x => x.application_id,
                        principalTable: "membership_applications",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_cash_entries_application_id",
                table: "cash_entries",
                column: "application_id");

            migrationBuilder.CreateIndex(
                name: "ix_cash_entries_bank_transaction_id",
                table: "cash_entries",
                column: "bank_transaction_id");

            migrationBuilder.CreateIndex(
                name: "ix_bank_transactions_matched_application_id",
                table: "bank_transactions",
                column: "matched_application_id");

            migrationBuilder.CreateIndex(
                name: "ix_application_persons_application_id",
                table: "application_persons",
                column: "application_id");

            migrationBuilder.CreateIndex(
                name: "ix_declarations_application_id",
                table: "declarations",
                column: "application_id");

            migrationBuilder.CreateIndex(
                name: "ix_declarations_member_id",
                table: "declarations",
                column: "member_id");

            migrationBuilder.CreateIndex(
                name: "ix_membership_applications_confirm_token_hash",
                table: "membership_applications",
                column: "confirm_token_hash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_membership_applications_email",
                table: "membership_applications",
                column: "email");

            migrationBuilder.CreateIndex(
                name: "ix_membership_applications_guardian_token_hash",
                table: "membership_applications",
                column: "guardian_token_hash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_membership_applications_member_id",
                table: "membership_applications",
                column: "member_id");

            migrationBuilder.CreateIndex(
                name: "ix_membership_applications_reference",
                table: "membership_applications",
                column: "reference",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_membership_applications_status",
                table: "membership_applications",
                column: "status");

            migrationBuilder.CreateIndex(
                name: "ix_onboarding_items_member_id_kind",
                table: "onboarding_items",
                columns: new[] { "member_id", "kind" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "application_persons");

            migrationBuilder.DropTable(
                name: "declarations");

            migrationBuilder.DropTable(
                name: "onboarding_items");

            migrationBuilder.DropTable(
                name: "membership_applications");

            migrationBuilder.DropIndex(
                name: "ix_cash_entries_application_id",
                table: "cash_entries");

            migrationBuilder.DropIndex(
                name: "ix_cash_entries_bank_transaction_id",
                table: "cash_entries");

            migrationBuilder.DropIndex(
                name: "ix_bank_transactions_matched_application_id",
                table: "bank_transactions");

            migrationBuilder.DropColumn(
                name: "application",
                table: "club_settings");

            migrationBuilder.DropColumn(
                name: "course",
                table: "club_settings");

            migrationBuilder.DropColumn(
                name: "application_id",
                table: "cash_entries");

            migrationBuilder.DropColumn(
                name: "matched_application_id",
                table: "bank_transactions");

            migrationBuilder.CreateIndex(
                name: "ix_cash_entries_bank_transaction_id",
                table: "cash_entries",
                column: "bank_transaction_id",
                unique: true);
        }
    }
}
