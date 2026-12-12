using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vereinsmeier.Api.Platform.Migrations
{
    /// <inheritdoc />
    public partial class ResolutionWithoutMeeting : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "without_meeting_reason",
                table: "resolutions",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "without_meeting_reason",
                table: "resolutions");
        }
    }
}
