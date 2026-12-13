using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vereinsmeier.Api.Platform.Migrations
{
    /// <inheritdoc />
    public partial class YearlyReview : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "review_reminder_months",
                table: "privacy_settings",
                type: "integer",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.CreateTable(
                name: "privacy_reviews",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    number = table.Column<int>(type: "integer", nullable: false),
                    started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    started_by = table.Column<string>(type: "text", nullable: false),
                    checklist = table.Column<string>(type: "text", nullable: false),
                    assessments = table.Column<string>(type: "text", nullable: false),
                    backup_tested_on = table.Column<DateOnly>(type: "date", nullable: true),
                    backup_note = table.Column<string>(type: "text", nullable: true),
                    summary = table.Column<string>(type: "text", nullable: true),
                    completed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    completed_on = table.Column<DateOnly>(type: "date", nullable: true),
                    completed_by = table.Column<string>(type: "text", nullable: true),
                    facts = table.Column<string>(type: "text", nullable: false),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_privacy_reviews", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_privacy_reviews_number",
                table: "privacy_reviews",
                column: "number",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "privacy_reviews");

            migrationBuilder.DropColumn(
                name: "review_reminder_months",
                table: "privacy_settings");
        }
    }
}
