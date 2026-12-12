using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vereinsmeier.Api.Platform.Migrations
{
    /// <inheritdoc />
    public partial class ExpenseApprovals : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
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

            migrationBuilder.AddColumn<bool>(
                name: "review_pending",
                table: "cash_entries",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "expense_approvals",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    entry_id = table.Column<Guid>(type: "uuid", nullable: false),
                    function = table.Column<string>(type: "text", nullable: false),
                    account = table.Column<string>(type: "text", nullable: false),
                    by = table.Column<string>(type: "text", nullable: false),
                    at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_expense_approvals", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_expense_approvals_entry_id_account",
                table: "expense_approvals",
                columns: new[] { "entry_id", "account" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "expense_approvals");

            migrationBuilder.DropColumn(
                name: "created_by_account",
                table: "cash_entries");

            migrationBuilder.DropColumn(
                name: "created_by_function",
                table: "cash_entries");

            migrationBuilder.DropColumn(
                name: "review_pending",
                table: "cash_entries");
        }
    }
}
