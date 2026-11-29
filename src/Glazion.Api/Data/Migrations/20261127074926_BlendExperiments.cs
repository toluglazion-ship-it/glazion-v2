using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Glazion.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class BlendExperiments : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_Experiments_Cups",
                schema: "glazion",
                table: "Experiments");

            migrationBuilder.AddColumn<string>(
                name: "BlendJson",
                schema: "glazion",
                table: "Experiments",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Kind",
                schema: "glazion",
                table: "Experiments",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "line");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Experiments_Cups",
                schema: "glazion",
                table: "Experiments",
                sql: "\"CupCount\" BETWEEN 1 AND 200");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_Experiments_Cups",
                schema: "glazion",
                table: "Experiments");

            migrationBuilder.DropColumn(
                name: "BlendJson",
                schema: "glazion",
                table: "Experiments");

            migrationBuilder.DropColumn(
                name: "Kind",
                schema: "glazion",
                table: "Experiments");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Experiments_Cups",
                schema: "glazion",
                table: "Experiments",
                sql: "\"CupCount\" BETWEEN 1 AND 20");
        }
    }
}
