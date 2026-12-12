using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vereinsmeier.Api.Platform.Migrations
{
    /// <inheritdoc />
    public partial class MemberTakeover : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<DateOnly>(
                name: "applied_on",
                table: "members",
                type: "date",
                nullable: true,
                oldClrType: typeof(DateOnly),
                oldType: "date");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "taken_over_at",
                table: "members",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "taken_over_by",
                table: "members",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "takeover_resolution_id",
                table: "members",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "takeover_persons",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    status = table.Column<string>(type: "text", nullable: false),
                    note = table.Column<string>(type: "text", nullable: true),
                    choices = table.Column<string>(type: "text", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    decided_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    decided_by = table.Column<string>(type: "text", nullable: true),
                    merged_into_id = table.Column<Guid>(type: "uuid", nullable: true),
                    merged_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    member_id = table.Column<Guid>(type: "uuid", nullable: true),
                    application_id = table.Column<Guid>(type: "uuid", nullable: true),
                    member_type = table.Column<string>(type: "text", nullable: false),
                    exemption_proof_until = table.Column<DateOnly>(type: "date", nullable: true),
                    household_person_id = table.Column<Guid>(type: "uuid", nullable: true),
                    household_member_id = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_takeover_persons", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "takeover_sources",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "text", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    layout = table.Column<string>(type: "text", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<string>(type: "text", nullable: false),
                    last_import_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_import_by = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_takeover_sources", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "takeover_invitations",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    person_id = table.Column<Guid>(type: "uuid", nullable: false),
                    email = table.Column<string>(type: "text", nullable: false),
                    token_hash = table.Column<string>(type: "text", nullable: false),
                    sent_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    sent_by = table.Column<string>(type: "text", nullable: false),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    revoked_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    submitted_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    answers = table.Column<string>(type: "text", nullable: true),
                    declarations = table.Column<string>(type: "text", nullable: false),
                    guardian_name = table.Column<string>(type: "text", nullable: true),
                    guardian_email = table.Column<string>(type: "text", nullable: true),
                    guardian_token_hash = table.Column<string>(type: "text", nullable: true),
                    completed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    reviewed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    reviewed_by = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_takeover_invitations", x => x.id);
                    table.ForeignKey(
                        name: "fk_takeover_invitations_takeover_persons_person_id",
                        column: x => x.person_id,
                        principalTable: "takeover_persons",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "takeover_rows",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    source_id = table.Column<Guid>(type: "uuid", nullable: false),
                    person_id = table.Column<Guid>(type: "uuid", nullable: false),
                    key_hash = table.Column<string>(type: "text", nullable: false),
                    natural_key_hash = table.Column<string>(type: "text", nullable: false),
                    content_hash = table.Column<string>(type: "text", nullable: false),
                    data = table.Column<string>(type: "text", nullable: false),
                    imported_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    missing_since = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_takeover_rows", x => x.id);
                    table.ForeignKey(
                        name: "fk_takeover_rows_takeover_persons_person_id",
                        column: x => x.person_id,
                        principalTable: "takeover_persons",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_takeover_rows_takeover_sources_source_id",
                        column: x => x.source_id,
                        principalTable: "takeover_sources",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "takeover_rejections",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    row_id = table.Column<Guid>(type: "uuid", nullable: false),
                    target = table.Column<string>(type: "text", nullable: false),
                    target_id = table.Column<Guid>(type: "uuid", nullable: false),
                    at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    by = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_takeover_rejections", x => x.id);
                    table.ForeignKey(
                        name: "fk_takeover_rejections_takeover_rows_row_id",
                        column: x => x.row_id,
                        principalTable: "takeover_rows",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_takeover_invitations_guardian_token_hash",
                table: "takeover_invitations",
                column: "guardian_token_hash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_takeover_invitations_person_id",
                table: "takeover_invitations",
                column: "person_id");

            migrationBuilder.CreateIndex(
                name: "ix_takeover_invitations_token_hash",
                table: "takeover_invitations",
                column: "token_hash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_takeover_rejections_row_id",
                table: "takeover_rejections",
                column: "row_id");

            migrationBuilder.CreateIndex(
                name: "ix_takeover_rows_person_id",
                table: "takeover_rows",
                column: "person_id");

            migrationBuilder.CreateIndex(
                name: "ix_takeover_rows_source_id_key_hash",
                table: "takeover_rows",
                columns: new[] { "source_id", "key_hash" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "takeover_invitations");

            migrationBuilder.DropTable(
                name: "takeover_rejections");

            migrationBuilder.DropTable(
                name: "takeover_rows");

            migrationBuilder.DropTable(
                name: "takeover_persons");

            migrationBuilder.DropTable(
                name: "takeover_sources");

            migrationBuilder.DropColumn(
                name: "taken_over_at",
                table: "members");

            migrationBuilder.DropColumn(
                name: "taken_over_by",
                table: "members");

            migrationBuilder.DropColumn(
                name: "takeover_resolution_id",
                table: "members");

            migrationBuilder.AlterColumn<DateOnly>(
                name: "applied_on",
                table: "members",
                type: "date",
                nullable: false,
                defaultValue: new DateOnly(1, 1, 1),
                oldClrType: typeof(DateOnly),
                oldType: "date",
                oldNullable: true);
        }
    }
}
