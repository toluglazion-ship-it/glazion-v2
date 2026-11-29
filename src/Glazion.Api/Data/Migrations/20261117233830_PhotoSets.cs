using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Glazion.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class PhotoSets : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "SetId",
                schema: "glazion",
                table: "Uploads",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "PhotoSetId",
                schema: "glazion",
                table: "ImageAssets",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Uploads_SetId",
                schema: "glazion",
                table: "Uploads",
                column: "SetId");

            migrationBuilder.CreateIndex(
                name: "IX_ImageAssets_PhotoSetId",
                schema: "glazion",
                table: "ImageAssets",
                column: "PhotoSetId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Uploads_SetId",
                schema: "glazion",
                table: "Uploads");

            migrationBuilder.DropIndex(
                name: "IX_ImageAssets_PhotoSetId",
                schema: "glazion",
                table: "ImageAssets");

            migrationBuilder.DropColumn(
                name: "SetId",
                schema: "glazion",
                table: "Uploads");

            migrationBuilder.DropColumn(
                name: "PhotoSetId",
                schema: "glazion",
                table: "ImageAssets");
        }
    }
}
