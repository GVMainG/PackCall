using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PackCall.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class TelegramDeliveryPolicy : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "circuit_open_until",
                table: "telegram_bot_quotas",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "circuit_step",
                table: "telegram_bot_quotas",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "consecutive_failures",
                table: "telegram_bot_quotas",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTime>(
                name: "limited_until",
                table: "telegram_bot_quotas",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "missing_retry_after",
                table: "telegram_bot_quotas",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTime>(
                name: "probe_expires_at",
                table: "telegram_bot_quotas",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "probe_id",
                table: "telegram_bot_quotas",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "telegram_budget_stars",
                table: "campaigns",
                type: "numeric(16,1)",
                precision: 16,
                scale: 1,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<decimal>(
                name: "telegram_reserved_stars",
                table: "campaigns",
                type: "numeric(16,1)",
                precision: 16,
                scale: 1,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddCheckConstraint(
                name: "ck_campaigns_telegram_budget",
                table: "campaigns",
                sql: "telegram_reserved_stars >= 0 AND telegram_reserved_stars <= telegram_budget_stars");

            migrationBuilder.Sql("""
                UPDATE telegram_bot_quotas
                SET limited_until = next_request_at
                WHERE next_request_at > statement_timestamp()
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_campaigns_telegram_budget",
                table: "campaigns");

            migrationBuilder.DropColumn(
                name: "circuit_open_until",
                table: "telegram_bot_quotas");

            migrationBuilder.DropColumn(
                name: "circuit_step",
                table: "telegram_bot_quotas");

            migrationBuilder.DropColumn(
                name: "consecutive_failures",
                table: "telegram_bot_quotas");

            migrationBuilder.DropColumn(
                name: "limited_until",
                table: "telegram_bot_quotas");

            migrationBuilder.DropColumn(
                name: "missing_retry_after",
                table: "telegram_bot_quotas");

            migrationBuilder.DropColumn(
                name: "probe_expires_at",
                table: "telegram_bot_quotas");

            migrationBuilder.DropColumn(
                name: "probe_id",
                table: "telegram_bot_quotas");

            migrationBuilder.DropColumn(
                name: "telegram_budget_stars",
                table: "campaigns");

            migrationBuilder.DropColumn(
                name: "telegram_reserved_stars",
                table: "campaigns");
        }
    }
}
