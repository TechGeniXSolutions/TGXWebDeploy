using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DeployAgent.Infrastructure.Storage.Migrations
{
    /// <inheritdoc />
    public partial class Connections : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "AllowServerProxy",
                table: "Projects",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "ApiPath",
                table: "Projects",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "ConfigFile",
                table: "Projects",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "ConfigKey",
                table: "Projects",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "ProxyPath",
                table: "Projects",
                type: "TEXT",
                nullable: false,
                defaultValue: "/api");

            migrationBuilder.AddColumn<string>(
                name: "ReplacedOrigins",
                table: "Projects",
                type: "TEXT",
                nullable: false,
                defaultValue: "[]");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AllowServerProxy",
                table: "Projects");

            migrationBuilder.DropColumn(
                name: "ApiPath",
                table: "Projects");

            migrationBuilder.DropColumn(
                name: "ConfigFile",
                table: "Projects");

            migrationBuilder.DropColumn(
                name: "ConfigKey",
                table: "Projects");

            migrationBuilder.DropColumn(
                name: "ProxyPath",
                table: "Projects");

            migrationBuilder.DropColumn(
                name: "ReplacedOrigins",
                table: "Projects");
        }
    }
}
