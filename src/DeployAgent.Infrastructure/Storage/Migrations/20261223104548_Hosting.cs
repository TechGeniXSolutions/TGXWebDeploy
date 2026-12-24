using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DeployAgent.Infrastructure.Storage.Migrations
{
    /// <inheritdoc />
    public partial class Hosting : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "CertificateThumbprint",
                table: "Projects",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "EnvironmentName",
                table: "Projects",
                type: "TEXT",
                nullable: false,
                defaultValue: "Production");

            migrationBuilder.AddColumn<string>(
                name: "HostName",
                table: "Projects",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<bool>(
                name: "OpenFirewall",
                table: "Projects",
                type: "INTEGER",
                nullable: false,
                defaultValue: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "CertificateThumbprint",
                table: "Projects");

            migrationBuilder.DropColumn(
                name: "EnvironmentName",
                table: "Projects");

            migrationBuilder.DropColumn(
                name: "HostName",
                table: "Projects");

            migrationBuilder.DropColumn(
                name: "OpenFirewall",
                table: "Projects");
        }
    }
}
