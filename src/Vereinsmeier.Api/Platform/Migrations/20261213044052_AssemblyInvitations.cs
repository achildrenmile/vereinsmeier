using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vereinsmeier.Api.Platform.Migrations
{
    /// <inheritdoc />
    public partial class AssemblyInvitations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "not_invited_count",
                table: "meetings",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "assembly_invitations",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    meeting_id = table.Column<Guid>(type: "uuid", nullable: false),
                    member_id = table.Column<Guid>(type: "uuid", nullable: false),
                    sent_mail_id = table.Column<long>(type: "bigint", nullable: true),
                    delivered_on = table.Column<DateOnly>(type: "date", nullable: true),
                    recorded_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    recorded_by = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_assembly_invitations", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_assembly_invitations_meeting_id_member_id",
                table: "assembly_invitations",
                columns: new[] { "meeting_id", "member_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_assembly_invitations_member_id",
                table: "assembly_invitations",
                column: "member_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "assembly_invitations");

            migrationBuilder.DropColumn(
                name: "not_invited_count",
                table: "meetings");
        }
    }
}
