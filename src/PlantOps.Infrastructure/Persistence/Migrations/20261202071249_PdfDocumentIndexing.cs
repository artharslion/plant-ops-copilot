using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PlantOps.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class PdfDocumentIndexing : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_DocumentChunks_VersionId_Ordinal",
                table: "DocumentChunks");

            migrationBuilder.DropCheckConstraint(
                name: "CK_DocumentChunk",
                table: "DocumentChunks");

            migrationBuilder.AlterColumn<string>(
                name: "ParserVersion",
                table: "DocumentVersions",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "text",
                oldNullable: true);

            migrationBuilder.AddColumn<int>(
                name: "IndexAttempts",
                table: "DocumentVersions",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "IndexErrorCode",
                table: "DocumentVersions",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "IndexLeaseUntil",
                table: "DocumentVersions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "IndexedAt",
                table: "DocumentVersions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "PageCount",
                table: "DocumentVersions",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "EndPage",
                table: "DocumentChunks",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PrintedPageLabel",
                table: "DocumentChunks",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "StartPage",
                table: "DocumentChunks",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_DocumentVersions_IndexStatus_UploadedAt_Id",
                table: "DocumentVersions",
                columns: new[] { "IndexStatus", "UploadedAt", "Id" },
                filter: "\"IndexStatus\" IN ('Pending', 'Processing')");

            migrationBuilder.CreateIndex(
                name: "IX_DocumentChunks_VersionId_ParserVersion_Ordinal",
                table: "DocumentChunks",
                columns: new[] { "VersionId", "ParserVersion", "Ordinal" },
                unique: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_DocumentChunk",
                table: "DocumentChunks",
                sql: "\"Ordinal\" >= 0 AND \"Ordinal\" < 512 AND \"StartLine\" > 0 AND \"EndLine\" >= \"StartLine\" AND ((\"StartPage\" IS NULL AND \"EndPage\" IS NULL) OR (\"StartPage\" > 0 AND \"EndPage\" >= \"StartPage\"))");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_DocumentVersions_IndexStatus_UploadedAt_Id",
                table: "DocumentVersions");

            migrationBuilder.DropIndex(
                name: "IX_DocumentChunks_VersionId_ParserVersion_Ordinal",
                table: "DocumentChunks");

            migrationBuilder.DropCheckConstraint(
                name: "CK_DocumentChunk",
                table: "DocumentChunks");

            migrationBuilder.DropColumn(
                name: "IndexAttempts",
                table: "DocumentVersions");

            migrationBuilder.DropColumn(
                name: "IndexErrorCode",
                table: "DocumentVersions");

            migrationBuilder.DropColumn(
                name: "IndexLeaseUntil",
                table: "DocumentVersions");

            migrationBuilder.DropColumn(
                name: "IndexedAt",
                table: "DocumentVersions");

            migrationBuilder.DropColumn(
                name: "PageCount",
                table: "DocumentVersions");

            migrationBuilder.DropColumn(
                name: "EndPage",
                table: "DocumentChunks");

            migrationBuilder.DropColumn(
                name: "PrintedPageLabel",
                table: "DocumentChunks");

            migrationBuilder.DropColumn(
                name: "StartPage",
                table: "DocumentChunks");

            migrationBuilder.AlterColumn<string>(
                name: "ParserVersion",
                table: "DocumentVersions",
                type: "text",
                nullable: true,
                oldClrType: typeof(string),
                oldType: "character varying(32)",
                oldMaxLength: 32,
                oldNullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_DocumentChunks_VersionId_Ordinal",
                table: "DocumentChunks",
                columns: new[] { "VersionId", "Ordinal" },
                unique: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_DocumentChunk",
                table: "DocumentChunks",
                sql: "\"Ordinal\" >= 0 AND \"Ordinal\" < 256 AND \"StartLine\" > 0 AND \"EndLine\" >= \"StartLine\"");
        }
    }
}
