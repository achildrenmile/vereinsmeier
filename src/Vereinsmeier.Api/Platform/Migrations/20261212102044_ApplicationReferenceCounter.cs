using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vereinsmeier.Api.Platform.Migrations
{
    /// <inheritdoc />
    public partial class ApplicationReferenceCounter : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "application_reference_counters",
                columns: table => new
                {
                    year = table.Column<int>(type: "integer", nullable: false),
                    last_number = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_application_reference_counters", x => x.year);
                });

            // Continue after the references already assigned. The audit log also knows those of deleted applications.
            migrationBuilder.Sql("""
                INSERT INTO application_reference_counters (year, last_number)
                SELECT split_part(used, '-', 1)::int, max(split_part(used, '-', 2)::int)
                FROM (
                    SELECT substring(reference from '-A-([0-9]{4}-[0-9]{1,9})$') AS used FROM membership_applications
                    UNION ALL
                    SELECT substring(changes from '"Reference":\[null,"[^"]*-A-([0-9]{4}-[0-9]{1,9})"\]') FROM audit_entries WHERE entity = 'MembershipApplication'
                ) AS assigned
                WHERE used IS NOT NULL
                GROUP BY 1;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "application_reference_counters");
        }
    }
}
