using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PackCall.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class DeliveryOperator : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Nullable-колонка без backfill старых строк: legacy NULL-маршрут обслуживается по каналу бессрочно.
            migrationBuilder.AddColumn<string>(
                name: "operator",
                table: "deliveries",
                type: "character varying(64)",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "operator",
                table: "deliveries");
        }
    }
}