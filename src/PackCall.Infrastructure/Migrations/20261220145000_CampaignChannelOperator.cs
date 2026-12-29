using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PackCall.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class CampaignChannelOperator : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Nullable-колонка без backfill: перенос маршрутов старых БД отложен владельцем (E08-REQ-19).
            migrationBuilder.AddColumn<string>(
                name: "operator",
                table: "campaign_channels",
                type: "character varying(64)",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "operator",
                table: "campaign_channels");
        }
    }
}
