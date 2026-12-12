using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vereinsmeier.Api.Platform.Migrations
{
    /// <inheritdoc />
    public partial class DunningPauses : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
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

            migrationBuilder.CreateIndex(
                name: "ix_dunning_pauses_member_id",
                table: "dunning_pauses",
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
                name: "dunning_pauses");

            migrationBuilder.AddColumn<bool>(
                name: "dunning_paused",
                table: "fee_claims",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }
    }
}
