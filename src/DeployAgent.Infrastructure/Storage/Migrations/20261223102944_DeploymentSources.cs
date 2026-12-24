using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DeployAgent.Infrastructure.Storage.Migrations
{
    /// <inheritdoc />
    public partial class DeploymentSources : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "BackendSource",
                table: "Projects",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "FrontendSource",
                table: "Projects",
                type: "TEXT",
                nullable: false,
                defaultValue: "");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "BackendSource",
                table: "Projects");

            migrationBuilder.DropColumn(
                name: "FrontendSource",
                table: "Projects");
        }
    }
}
