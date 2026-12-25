using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vereinsmeier.Api.Platform.Migrations
{
    /// <inheritdoc />
    public partial class PaymentCorrections : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "void_reason",
                table: "fee_payments",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "voided_at",
                table: "fee_payments",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "voided_by",
                table: "fee_payments",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "previous_category",
                table: "cash_entries",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "void_reason",
                table: "cash_entries",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "void_round",
                table: "cash_entries",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "voided_at",
                table: "cash_entries",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "voided_by",
                table: "cash_entries",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "voided_by_account",
                table: "cash_entries",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "voided_by_function",
                table: "cash_entries",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "voided_by_member_id",
                table: "cash_entries",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "payment_corrections",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "text", nullable: false),
                    bank_transaction_id = table.Column<Guid>(type: "uuid", nullable: false),
                    claim_id = table.Column<Guid>(type: "uuid", nullable: true),
                    amount = table.Column<decimal>(type: "numeric(12,2)", precision: 12, scale: 2, nullable: false),
                    category = table.Column<string>(type: "text", nullable: true),
                    reason = table.Column<string>(type: "text", nullable: false),
                    at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    by = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_payment_corrections", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_payment_corrections_bank_transaction_id",
                table: "payment_corrections",
                column: "bank_transaction_id");

            migrationBuilder.CreateIndex(
                name: "ix_payment_corrections_claim_id",
                table: "payment_corrections",
                column: "claim_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "payment_corrections");

            migrationBuilder.DropColumn(
                name: "void_reason",
                table: "fee_payments");

            migrationBuilder.DropColumn(
                name: "voided_at",
                table: "fee_payments");

            migrationBuilder.DropColumn(
                name: "voided_by",
                table: "fee_payments");

            migrationBuilder.DropColumn(
                name: "previous_category",
                table: "cash_entries");

            migrationBuilder.DropColumn(
                name: "void_reason",
                table: "cash_entries");

            migrationBuilder.DropColumn(
                name: "void_round",
                table: "cash_entries");

            migrationBuilder.DropColumn(
                name: "voided_at",
                table: "cash_entries");

            migrationBuilder.DropColumn(
                name: "voided_by",
                table: "cash_entries");

            migrationBuilder.DropColumn(
                name: "voided_by_account",
                table: "cash_entries");

            migrationBuilder.DropColumn(
                name: "voided_by_function",
                table: "cash_entries");

            migrationBuilder.DropColumn(
                name: "voided_by_member_id",
                table: "cash_entries");
        }
    }
}
