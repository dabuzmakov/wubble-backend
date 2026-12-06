using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Wubble.Api.Migrations
{
    /// <inheritdoc />
    public partial class AddIncidentFailureThreshold : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "FailureThreshold",
                table: "Incidents",
                type: "integer",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "FailureThreshold",
                table: "Incidents");
        }
    }
}
