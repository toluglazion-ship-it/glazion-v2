using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Glazion.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class WorkEmails : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "NotifiedAt",
                schema: "glazion",
                table: "TileTaskEvents",
                type: "timestamp with time zone",
                nullable: true);

            // History from before emails existed isn't news: count it as already looked at.
            migrationBuilder.Sql("UPDATE glazion.\"TileTaskEvents\" SET \"NotifiedAt\" = now();");

            migrationBuilder.CreateTable(
                name: "EmailLogs",
                schema: "glazion",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Kind = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    Key = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    SentAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EmailLogs", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_TileTaskEvents_NotifiedAt",
                schema: "glazion",
                table: "TileTaskEvents",
                column: "NotifiedAt",
                filter: "\"NotifiedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_EmailLogs_Kind_Key",
                schema: "glazion",
                table: "EmailLogs",
                columns: new[] { "Kind", "Key" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "EmailLogs",
                schema: "glazion");

            migrationBuilder.DropIndex(
                name: "IX_TileTaskEvents_NotifiedAt",
                schema: "glazion",
                table: "TileTaskEvents");

            migrationBuilder.DropColumn(
                name: "NotifiedAt",
                schema: "glazion",
                table: "TileTaskEvents");
        }
    }
}
