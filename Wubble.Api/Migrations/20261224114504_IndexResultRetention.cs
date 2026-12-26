using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Wubble.Api.Migrations
{
    /// <inheritdoc />
    public partial class IndexResultRetention : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_CheckResults_StartedAt",
                table: "CheckResults",
                column: "StartedAt");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_CheckResults_StartedAt",
                table: "CheckResults");
        }
    }
}
