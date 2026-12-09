using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EchoWave.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class IntervalFramesDone : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "frames_done",
                table: "propagation_intervals",
                type: "integer",
                nullable: false,
                defaultValue: 0);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "frames_done",
                table: "propagation_intervals");
        }
    }
}
