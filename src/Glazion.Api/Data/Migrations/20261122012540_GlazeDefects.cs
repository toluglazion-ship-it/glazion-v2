using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Glazion.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class GlazeDefects : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "GlazeDefect",
                schema: "glazion",
                table: "Uploads",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "GlazeDefect",
                schema: "glazion",
                table: "ImageAssets",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "GlazeDefect",
                schema: "glazion",
                table: "Uploads");

            migrationBuilder.DropColumn(
                name: "GlazeDefect",
                schema: "glazion",
                table: "ImageAssets");
        }
    }
}
