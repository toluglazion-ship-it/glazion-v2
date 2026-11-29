using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Glazion.Api.Data.Migrations
{
    /// <inheritdoc />
    /// <summary>One photo of several tiles side by side (meeting 2026-11-17): photo-to-tile links and the extra clay bodies.</summary>
    public partial class PhotosOfSeveralTiles : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<List<string>>(
                name: "ExtraClayBodies",
                schema: "glazion",
                table: "Uploads",
                type: "text[]",
                nullable: false,
                defaultValueSql: "'{}'::text[]");

            migrationBuilder.AddColumn<List<string>>(
                name: "ExtraClayBodies",
                schema: "glazion",
                table: "ImageAssets",
                type: "text[]",
                nullable: false,
                defaultValueSql: "'{}'::text[]");

            migrationBuilder.CreateTable(
                name: "TileTaskPhotos",
                schema: "glazion",
                columns: table => new
                {
                    TileTaskId = table.Column<Guid>(type: "uuid", nullable: false),
                    UploadId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TileTaskPhotos", x => new { x.TileTaskId, x.UploadId });
                    table.ForeignKey(
                        name: "FK_TileTaskPhotos_TileTasks_TileTaskId",
                        column: x => x.TileTaskId,
                        principalSchema: "glazion",
                        principalTable: "TileTasks",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_TileTaskPhotos_Uploads_UploadId",
                        column: x => x.UploadId,
                        principalSchema: "glazion",
                        principalTable: "Uploads",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_TileTaskPhotos_UploadId",
                schema: "glazion",
                table: "TileTaskPhotos",
                column: "UploadId");

            // Every photo taken so far shows the one tile it was taken for.
            migrationBuilder.Sql(@"INSERT INTO glazion.""TileTaskPhotos"" (""TileTaskId"", ""UploadId"")
                SELECT ""TileTaskId"", ""Id"" FROM glazion.""Uploads"" WHERE ""TileTaskId"" IS NOT NULL ON CONFLICT DO NOTHING;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "TileTaskPhotos",
                schema: "glazion");

            migrationBuilder.DropColumn(
                name: "ExtraClayBodies",
                schema: "glazion",
                table: "Uploads");

            migrationBuilder.DropColumn(
                name: "ExtraClayBodies",
                schema: "glazion",
                table: "ImageAssets");
        }
    }
}
