using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vereinsmeier.Api.Platform.Migrations
{
    /// <inheritdoc />
    public partial class PaperArchive : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_resolutions_body_date_number",
                table: "resolutions");

            migrationBuilder.AddColumn<Guid>(
                name: "archive_document_id",
                table: "resolutions",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "entered_at",
                table: "resolutions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "entered_by",
                table: "resolutions",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "historic",
                table: "resolutions",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "original_number",
                table: "resolutions",
                type: "text",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "archive_batches",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_archive_batches", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "archive_file_deletions",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    storage_key = table.Column<string>(type: "text", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    failed_days = table.Column<int>(type: "integer", nullable: false),
                    last_failed_on = table.Column<DateOnly>(type: "date", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_archive_file_deletions", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "archive_scans",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    batch_id = table.Column<Guid>(type: "uuid", nullable: false),
                    sha256 = table.Column<string>(type: "text", nullable: false),
                    file_name = table.Column<string>(type: "text", nullable: false),
                    content_type = table.Column<string>(type: "text", nullable: false),
                    size = table.Column<long>(type: "bigint", nullable: false),
                    storage_key = table.Column<string>(type: "text", nullable: false),
                    page_count = table.Column<int>(type: "integer", nullable: false),
                    status = table.Column<string>(type: "text", nullable: false),
                    attempts = table.Column<int>(type: "integer", nullable: false),
                    claimed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    claim_token = table.Column<Guid>(type: "uuid", nullable: true),
                    failure = table.Column<string>(type: "text", nullable: true),
                    uploaded_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    uploaded_by = table.Column<string>(type: "text", nullable: false),
                    processed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    reduced_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    content_pages = table.Column<List<int>>(type: "integer[]", nullable: false),
                    page_fingerprints = table.Column<List<string>>(type: "text[]", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_archive_scans", x => x.id);
                    table.ForeignKey(
                        name: "fk_archive_scans_archive_batches_batch_id",
                        column: x => x.batch_id,
                        principalTable: "archive_batches",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "archive_documents",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    scan_id = table.Column<Guid>(type: "uuid", nullable: false),
                    first_page = table.Column<int>(type: "integer", nullable: false),
                    last_page = table.Column<int>(type: "integer", nullable: false),
                    status = table.Column<string>(type: "text", nullable: false),
                    suggested_type = table.Column<string>(type: "text", nullable: false),
                    suggested_date = table.Column<DateOnly>(type: "date", nullable: true),
                    suggested_title = table.Column<string>(type: "text", nullable: true),
                    suggested_person_ids = table.Column<List<Guid>>(type: "uuid[]", nullable: false),
                    reasons = table.Column<string>(type: "text", nullable: false),
                    unclear_reason = table.Column<string>(type: "text", nullable: true),
                    type = table.Column<string>(type: "text", nullable: true),
                    date = table.Column<DateOnly>(type: "date", nullable: true),
                    title = table.Column<string>(type: "text", nullable: true),
                    person_ids = table.Column<List<Guid>>(type: "uuid[]", nullable: false),
                    filed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    filed_by = table.Column<string>(type: "text", nullable: true),
                    retain_until = table.Column<DateOnly>(type: "date", nullable: true),
                    resolution_id = table.Column<Guid>(type: "uuid", nullable: true),
                    receipt_id = table.Column<Guid>(type: "uuid", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    removal_pending = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_archive_documents", x => x.id);
                    table.ForeignKey(
                        name: "fk_archive_documents_archive_scans_scan_id",
                        column: x => x.scan_id,
                        principalTable: "archive_scans",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "archive_pages",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    scan_id = table.Column<Guid>(type: "uuid", nullable: false),
                    number = table.Column<int>(type: "integer", nullable: false),
                    text = table.Column<string>(type: "text", nullable: false),
                    letters = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_archive_pages", x => x.id);
                    table.ForeignKey(
                        name: "fk_archive_pages_archive_scans_scan_id",
                        column: x => x.scan_id,
                        principalTable: "archive_scans",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_resolutions_body_historic_date_number",
                table: "resolutions",
                columns: new[] { "body", "historic", "date", "number" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_resolutions_body_number",
                table: "resolutions",
                columns: new[] { "body", "number" },
                unique: true,
                filter: "historic");

            migrationBuilder.CreateIndex(
                name: "ix_archive_documents_scan_id",
                table: "archive_documents",
                column: "scan_id");

            migrationBuilder.CreateIndex(
                name: "ix_archive_documents_status",
                table: "archive_documents",
                column: "status");

            migrationBuilder.CreateIndex(
                name: "ix_archive_file_deletions_storage_key",
                table: "archive_file_deletions",
                column: "storage_key",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_archive_pages_scan_id_number",
                table: "archive_pages",
                columns: new[] { "scan_id", "number" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_archive_scans_batch_id",
                table: "archive_scans",
                column: "batch_id");

            migrationBuilder.CreateIndex(
                name: "ix_archive_scans_sha256",
                table: "archive_scans",
                column: "sha256",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_archive_scans_status_uploaded_at",
                table: "archive_scans",
                columns: new[] { "status", "uploaded_at" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "archive_documents");

            migrationBuilder.DropTable(
                name: "archive_file_deletions");

            migrationBuilder.DropTable(
                name: "archive_pages");

            migrationBuilder.DropTable(
                name: "archive_scans");

            migrationBuilder.DropTable(
                name: "archive_batches");

            migrationBuilder.DropIndex(
                name: "ix_resolutions_body_historic_date_number",
                table: "resolutions");

            migrationBuilder.DropIndex(
                name: "ix_resolutions_body_number",
                table: "resolutions");

            migrationBuilder.DropColumn(
                name: "archive_document_id",
                table: "resolutions");

            migrationBuilder.DropColumn(
                name: "entered_at",
                table: "resolutions");

            migrationBuilder.DropColumn(
                name: "entered_by",
                table: "resolutions");

            migrationBuilder.DropColumn(
                name: "historic",
                table: "resolutions");

            migrationBuilder.DropColumn(
                name: "original_number",
                table: "resolutions");

            migrationBuilder.CreateIndex(
                name: "ix_resolutions_body_date_number",
                table: "resolutions",
                columns: new[] { "body", "date", "number" },
                unique: true);
        }
    }
}
