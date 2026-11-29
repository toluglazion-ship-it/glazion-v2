using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Glazion.Api.Data.Migrations
{
    /// <summary>
    /// Codes without zeros in front of the numbers (meeting 2026-11-13): U01 → U1, U01-B1 → U1-B1, U01-B1-001 → U1-B1-1,
    /// in every column that holds one, including the codes kept in cup experiment steps and in notes. No two codes can
    /// become the same: the old ones always had two-digit participants and three-digit variations.
    /// </summary>
    public partial class CodesWithoutZeros : Migration
    {
        private const string Participant = @"'^([A-Z])0+([1-9][0-9]?)$', '\1\2'";

        /// <summary>A text with codes in it, rewritten: participant zeros first, then variation zeros.</summary>
        private static string InText(string column) =>
            $@"regexp_replace(regexp_replace({column}, '\m([A-Z])0+([1-9][0-9]?)-B([1-9][0-9]{{0,2}})', '\1\2-B\3', 'g'), '\m([A-Z][1-9][0-9]?-B[1-9][0-9]{{0,2}}-)0+([1-9][0-9]*)', '\1\2', 'g')";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql($@"UPDATE glazion.""Users"" SET ""ParticipantCode"" = regexp_replace(""ParticipantCode"", {Participant}) WHERE ""ParticipantCode"" ~ '^[A-Z]0+[1-9][0-9]?$';");
            migrationBuilder.Sql($@"UPDATE glazion.""DeletedAccountArchives"" SET ""ParticipantCode"" = regexp_replace(""ParticipantCode"", {Participant}) WHERE ""ParticipantCode"" ~ '^[A-Z]0+[1-9][0-9]?$';");
            migrationBuilder.Sql($@"UPDATE glazion.""BaseGlazes"" SET ""ParticipantCode"" = regexp_replace(""ParticipantCode"", {Participant}) WHERE ""ParticipantCode"" ~ '^[A-Z]0+[1-9][0-9]?$';");
            migrationBuilder.Sql($@"UPDATE glazion.""BaseGlazes"" SET ""Code"" = {InText(@"""Code""")} WHERE ""Code"" ~ '^[A-Z]0';");
            migrationBuilder.Sql($@"UPDATE glazion.""Recipes"" SET ""Code"" = {InText(@"""Code""")} WHERE ""Code"" IS NOT NULL;");
            migrationBuilder.Sql($@"UPDATE glazion.""ExperimentSteps"" SET ""CupsJson"" = ({InText(@"""CupsJson""::text")})::jsonb WHERE ""CupsJson""::text ~ '[A-Z][0-9]+-B[0-9]';");
            migrationBuilder.Sql($@"UPDATE glazion.""Experiments"" SET ""Name"" = {InText(@"""Name""")} WHERE ""Name"" ~ '[A-Z][0-9]+-B[0-9]';");
            migrationBuilder.Sql($@"UPDATE glazion.""BaseGlazes"" SET ""ChangeNote"" = {InText(@"""ChangeNote""")} WHERE ""ChangeNote"" ~ '[A-Z][0-9]+-B[0-9]';");
            migrationBuilder.Sql($@"UPDATE glazion.""TileTaskEvents"" SET ""Note"" = {InText(@"""Note""")} WHERE ""Note"" ~ '[A-Z][0-9]+-B[0-9]';");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Codes written on tiles in the new form stay as they are; there is nothing to put back.
        }
    }
}
