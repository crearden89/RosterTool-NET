using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Roster.Data.Migrations
{
    /// <inheritdoc />
    public partial class StoreLegacyNumbers : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "legacy_region_number",
                table: "stores",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "legacy_store_number",
                table: "stores",
                type: "int",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "legacy_region_number",
                table: "stores");

            migrationBuilder.DropColumn(
                name: "legacy_store_number",
                table: "stores");
        }
    }
}
