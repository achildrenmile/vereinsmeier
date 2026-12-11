using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vereinsmeier.Api.Platform.Migrations
{
    /// <inheritdoc />
    public partial class DocsInventoryOcr : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "suggested_amount_by_ocr",
                table: "receipts",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "suggested_date_by_ocr",
                table: "receipts",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "suggested_supplier_by_ocr",
                table: "receipts",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "photo_content_type",
                table: "inventory_items",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "photo_key",
                table: "inventory_items",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "photo_updated_at",
                table: "inventory_items",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "thumbnail_key",
                table: "inventory_items",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "suggested_amount_by_ocr",
                table: "receipts");

            migrationBuilder.DropColumn(
                name: "suggested_date_by_ocr",
                table: "receipts");

            migrationBuilder.DropColumn(
                name: "suggested_supplier_by_ocr",
                table: "receipts");

            migrationBuilder.DropColumn(
                name: "photo_content_type",
                table: "inventory_items");

            migrationBuilder.DropColumn(
                name: "photo_key",
                table: "inventory_items");

            migrationBuilder.DropColumn(
                name: "photo_updated_at",
                table: "inventory_items");

            migrationBuilder.DropColumn(
                name: "thumbnail_key",
                table: "inventory_items");
        }
    }
}
