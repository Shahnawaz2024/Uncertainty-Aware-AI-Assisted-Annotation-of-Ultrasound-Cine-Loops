using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EchoWave.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class IntervalTrustedEnds : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "trusted_end",
                table: "propagation_intervals",
                type: "boolean",
                nullable: false,
                defaultValue: true); // every interval stored before DECISIONS 36 ran between two anchors

            migrationBuilder.AddColumn<bool>(
                name: "trusted_start",
                table: "propagation_intervals",
                type: "boolean",
                nullable: false,
                defaultValue: true); // every interval stored before DECISIONS 36 ran between two anchors
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "trusted_end",
                table: "propagation_intervals");

            migrationBuilder.DropColumn(
                name: "trusted_start",
                table: "propagation_intervals");
        }
    }
}
