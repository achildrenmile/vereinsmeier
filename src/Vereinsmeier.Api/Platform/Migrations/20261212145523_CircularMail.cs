using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vereinsmeier.Api.Platform.Migrations
{
    /// <inheritdoc />
    public partial class CircularMail : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "circular_mail_id",
                table: "outbox_mails",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "delivery_open",
                table: "outbox_mails",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "last_attempt_at",
                table: "outbox_mails",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "reply_to",
                table: "outbox_mails",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "information_mails_off_at",
                table: "members",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "circular_mail",
                table: "club_settings",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.CreateTable(
                name: "circular_mails",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    status = table.Column<string>(type: "text", nullable: false),
                    kind = table.Column<string>(type: "text", nullable: false),
                    subject = table.Column<string>(type: "text", nullable: false),
                    body = table.Column<string>(type: "text", nullable: false),
                    audience = table.Column<string>(type: "text", nullable: false),
                    member_types = table.Column<string[]>(type: "text[]", nullable: false),
                    course_name = table.Column<string>(type: "text", nullable: true),
                    functions = table.Column<List<string>>(type: "text[]", nullable: false),
                    added_member_ids = table.Column<List<Guid>>(type: "uuid[]", nullable: false),
                    removed_member_ids = table.Column<List<Guid>>(type: "uuid[]", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<string>(type: "text", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_by = table.Column<string>(type: "text", nullable: false),
                    sent_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    sent_by = table.Column<string>(type: "text", nullable: true),
                    reply_to = table.Column<string>(type: "text", nullable: true),
                    content_sha256 = table.Column<string>(type: "text", nullable: true),
                    recipient_count = table.Column<int>(type: "integer", nullable: false),
                    person_count = table.Column<int>(type: "integer", nullable: false),
                    left_out_count = table.Column<int>(type: "integer", nullable: false),
                    resent_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    resent_by = table.Column<string>(type: "text", nullable: true),
                    confirmed_no_advertising = table.Column<bool>(type: "boolean", nullable: false),
                    stopped_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    stopped_by = table.Column<string>(type: "text", nullable: true),
                    stopped_count = table.Column<int>(type: "integer", nullable: false),
                    recipients_deleted_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_circular_mails", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "circular_test_mails",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    account_id = table.Column<string>(type: "text", nullable: false),
                    at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_circular_test_mails", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "circular_attachments",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    circular_mail_id = table.Column<Guid>(type: "uuid", nullable: false),
                    position = table.Column<int>(type: "integer", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    content_type = table.Column<string>(type: "text", nullable: false),
                    size = table.Column<int>(type: "integer", nullable: false),
                    sha256 = table.Column<string>(type: "text", nullable: false),
                    content = table.Column<byte[]>(type: "bytea", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_circular_attachments", x => x.id);
                    table.ForeignKey(
                        name: "fk_circular_attachments_circular_mails_circular_mail_id",
                        column: x => x.circular_mail_id,
                        principalTable: "circular_mails",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "circular_recipients",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    circular_mail_id = table.Column<Guid>(type: "uuid", nullable: false),
                    address = table.Column<string>(type: "text", nullable: false),
                    member_ids = table.Column<List<Guid>>(type: "uuid[]", nullable: false),
                    outbox_mail_id = table.Column<Guid>(type: "uuid", nullable: true),
                    stopped_reason = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_circular_recipients", x => x.id);
                    table.ForeignKey(
                        name: "fk_circular_recipients_circular_mails_circular_mail_id",
                        column: x => x.circular_mail_id,
                        principalTable: "circular_mails",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_outbox_mails_circular_mail_id_last_attempt_at",
                table: "outbox_mails",
                columns: new[] { "circular_mail_id", "last_attempt_at" });

            migrationBuilder.CreateIndex(
                name: "ix_circular_attachments_circular_mail_id",
                table: "circular_attachments",
                column: "circular_mail_id");

            migrationBuilder.CreateIndex(
                name: "ix_circular_mails_sent_at",
                table: "circular_mails",
                column: "sent_at");

            migrationBuilder.CreateIndex(
                name: "ix_circular_recipients_circular_mail_id_address",
                table: "circular_recipients",
                columns: new[] { "circular_mail_id", "address" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_circular_recipients_outbox_mail_id",
                table: "circular_recipients",
                column: "outbox_mail_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_circular_test_mails_account_id_at",
                table: "circular_test_mails",
                columns: new[] { "account_id", "at" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "circular_attachments");

            migrationBuilder.DropTable(
                name: "circular_recipients");

            migrationBuilder.DropTable(
                name: "circular_test_mails");

            migrationBuilder.DropTable(
                name: "circular_mails");

            migrationBuilder.DropIndex(
                name: "ix_outbox_mails_circular_mail_id_last_attempt_at",
                table: "outbox_mails");

            migrationBuilder.DropColumn(
                name: "circular_mail_id",
                table: "outbox_mails");

            migrationBuilder.DropColumn(
                name: "delivery_open",
                table: "outbox_mails");

            migrationBuilder.DropColumn(
                name: "last_attempt_at",
                table: "outbox_mails");

            migrationBuilder.DropColumn(
                name: "reply_to",
                table: "outbox_mails");

            migrationBuilder.DropColumn(
                name: "information_mails_off_at",
                table: "members");

            migrationBuilder.DropColumn(
                name: "circular_mail",
                table: "club_settings");
        }
    }
}
