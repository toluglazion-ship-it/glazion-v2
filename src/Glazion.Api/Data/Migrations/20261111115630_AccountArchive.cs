using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Glazion.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class AccountArchive : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "DeletedAt",
                schema: "glazion",
                table: "Users",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "LegalHold",
                schema: "glazion",
                table: "Users",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "LegalHoldAt",
                schema: "glazion",
                table: "Users",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "LegalHoldBy",
                schema: "glazion",
                table: "Users",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LegalHoldReason",
                schema: "glazion",
                table: "Users",
                type: "character varying(1000)",
                maxLength: 1000,
                nullable: true);

            // Accounts deleted before this change: mark them deleted, from their archive record.
            migrationBuilder.Sql("UPDATE glazion.\"Users\" u SET \"DeletedAt\" = a.\"DeletedAt\" FROM glazion.\"DeletedAccountArchives\" a WHERE a.\"UserId\" = u.\"Id\";");

            migrationBuilder.CreateTable(
                name: "AccountAuditEvents",
                schema: "glazion",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    Kind = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    ActorUserId = table.Column<Guid>(type: "uuid", nullable: false),
                    Note = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    At = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AccountAuditEvents", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Users_DeletedAt",
                schema: "glazion",
                table: "Users",
                column: "DeletedAt");

            migrationBuilder.CreateIndex(
                name: "IX_AccountAuditEvents_UserId_At",
                schema: "glazion",
                table: "AccountAuditEvents",
                columns: new[] { "UserId", "At" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AccountAuditEvents",
                schema: "glazion");

            migrationBuilder.DropIndex(
                name: "IX_Users_DeletedAt",
                schema: "glazion",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "DeletedAt",
                schema: "glazion",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "LegalHold",
                schema: "glazion",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "LegalHoldAt",
                schema: "glazion",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "LegalHoldBy",
                schema: "glazion",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "LegalHoldReason",
                schema: "glazion",
                table: "Users");
        }
    }
}
