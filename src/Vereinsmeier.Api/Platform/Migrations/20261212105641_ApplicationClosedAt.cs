using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vereinsmeier.Api.Platform.Migrations
{
    /// <inheritdoc />
    public partial class ApplicationClosedAt : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "closed_at",
                table: "membership_applications",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "closed_at",
                table: "membership_applications");
        }
    }
}
