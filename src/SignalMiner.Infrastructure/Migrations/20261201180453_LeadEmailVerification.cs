using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SignalMiner.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class LeadEmailVerification : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "EmailVerificationCheckedAt",
                table: "Leads",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "EmailVerificationStatus",
                table: "Leads",
                type: "text",
                nullable: false,
                defaultValue: "not_checked");

            migrationBuilder.AddColumn<string>(
                name: "EmailVerificationSubStatus",
                table: "Leads",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsEmailVerified",
                table: "Leads",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "EmailVerificationCheckedAt",
                table: "Leads");

            migrationBuilder.DropColumn(
                name: "EmailVerificationStatus",
                table: "Leads");

            migrationBuilder.DropColumn(
                name: "EmailVerificationSubStatus",
                table: "Leads");

            migrationBuilder.DropColumn(
                name: "IsEmailVerified",
                table: "Leads");
        }
    }
}
