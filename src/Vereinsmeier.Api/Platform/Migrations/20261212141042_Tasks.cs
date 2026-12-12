using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vereinsmeier.Api.Platform.Migrations
{
    /// <inheritdoc />
    public partial class Tasks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "tasks",
                table: "club_settings",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.CreateTable(
                name: "task_questions",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    resolution_id = table.Column<Guid>(type: "uuid", nullable: false),
                    answer = table.Column<string>(type: "text", nullable: true),
                    answered_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_task_questions", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "tasks",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    title = table.Column<string>(type: "text", nullable: false),
                    note = table.Column<string>(type: "text", nullable: true),
                    due_on = table.Column<DateOnly>(type: "date", nullable: false),
                    responsible_id = table.Column<Guid>(type: "uuid", nullable: true),
                    as_praesidium = table.Column<bool>(type: "boolean", nullable: false),
                    assigned_on = table.Column<DateOnly>(type: "date", nullable: false),
                    resolution_id = table.Column<Guid>(type: "uuid", nullable: true),
                    meeting_id = table.Column<Guid>(type: "uuid", nullable: true),
                    agenda_item = table.Column<string>(type: "text", nullable: true),
                    status = table.Column<string>(type: "text", nullable: false),
                    closed_on = table.Column<DateOnly>(type: "date", nullable: true),
                    closed_by = table.Column<string>(type: "text", nullable: true),
                    closed_by_member_id = table.Column<Guid>(type: "uuid", nullable: true),
                    closing_text = table.Column<string>(type: "text", nullable: true),
                    created_on = table.Column<DateOnly>(type: "date", nullable: false),
                    reminded_for = table.Column<DateOnly>(type: "date", nullable: true),
                    revision = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_tasks", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_task_questions_resolution_id",
                table: "task_questions",
                column: "resolution_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_tasks_meeting_id",
                table: "tasks",
                column: "meeting_id");

            migrationBuilder.CreateIndex(
                name: "ix_tasks_resolution_id",
                table: "tasks",
                column: "resolution_id");

            migrationBuilder.CreateIndex(
                name: "ix_tasks_responsible_id",
                table: "tasks",
                column: "responsible_id");

            migrationBuilder.CreateIndex(
                name: "ix_tasks_status_due_on",
                table: "tasks",
                columns: new[] { "status", "due_on" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "task_questions");

            migrationBuilder.DropTable(
                name: "tasks");

            migrationBuilder.DropColumn(
                name: "tasks",
                table: "club_settings");
        }
    }
}
