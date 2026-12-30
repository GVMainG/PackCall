using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PackCall.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class RetryChainConfirmation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "accepted_by_campaign_id",
                table: "deliveries",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "accepted_by_delivery_id",
                table: "deliveries",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "cancelled_by_campaign_id",
                table: "deliveries",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "cancelled_by_delivery_id",
                table: "deliveries",
                type: "uuid",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "accepted_by_campaign_id",
                table: "deliveries");

            migrationBuilder.DropColumn(
                name: "accepted_by_delivery_id",
                table: "deliveries");

            migrationBuilder.DropColumn(
                name: "cancelled_by_campaign_id",
                table: "deliveries");

            migrationBuilder.DropColumn(
                name: "cancelled_by_delivery_id",
                table: "deliveries");
        }
    }
}
