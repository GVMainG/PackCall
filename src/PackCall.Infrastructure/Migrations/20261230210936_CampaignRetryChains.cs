using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PackCall.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class CampaignRetryChains : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "parent_delivery_id",
                table: "deliveries",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "root_delivery_id",
                table: "deliveries",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "parent_campaign_id",
                table: "campaigns",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "root_campaign_id",
                table: "campaigns",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ux_deliveries_active_retry",
                table: "deliveries",
                column: "root_delivery_id",
                unique: true,
                filter: "root_delivery_id IS NOT NULL AND delivery_status IN (0, 1)");

            migrationBuilder.CreateIndex(
                name: "IX_campaigns_parent_campaign_id",
                table: "campaigns",
                column: "parent_campaign_id");

            migrationBuilder.AddForeignKey(
                name: "FK_campaigns_campaigns_parent_campaign_id",
                table: "campaigns",
                column: "parent_campaign_id",
                principalTable: "campaigns",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_campaigns_campaigns_parent_campaign_id",
                table: "campaigns");

            migrationBuilder.DropIndex(
                name: "ux_deliveries_active_retry",
                table: "deliveries");

            migrationBuilder.DropIndex(
                name: "IX_campaigns_parent_campaign_id",
                table: "campaigns");

            migrationBuilder.DropColumn(
                name: "parent_delivery_id",
                table: "deliveries");

            migrationBuilder.DropColumn(
                name: "root_delivery_id",
                table: "deliveries");

            migrationBuilder.DropColumn(
                name: "parent_campaign_id",
                table: "campaigns");

            migrationBuilder.DropColumn(
                name: "root_campaign_id",
                table: "campaigns");
        }
    }
}
