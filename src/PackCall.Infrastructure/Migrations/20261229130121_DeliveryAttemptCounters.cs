using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PackCall.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class DeliveryAttemptCounters : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "attempt_no",
                table: "delivery_status_journal",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "transition_no",
                table: "delivery_status_journal",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "attempt_count",
                table: "deliveries",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTime>(
                name: "next_attempt_at",
                table: "deliveries",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "transition_count",
                table: "deliveries",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "unknown_count",
                table: "deliveries",
                type: "integer",
                nullable: false,
                defaultValue: 0);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "attempt_no",
                table: "delivery_status_journal");

            migrationBuilder.DropColumn(
                name: "transition_no",
                table: "delivery_status_journal");

            migrationBuilder.DropColumn(
                name: "attempt_count",
                table: "deliveries");

            migrationBuilder.DropColumn(
                name: "next_attempt_at",
                table: "deliveries");

            migrationBuilder.DropColumn(
                name: "transition_count",
                table: "deliveries");

            migrationBuilder.DropColumn(
                name: "unknown_count",
                table: "deliveries");
        }
    }
}
