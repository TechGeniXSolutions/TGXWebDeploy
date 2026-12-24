using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DeployAgent.Infrastructure.Storage.Migrations
{
    /// <inheritdoc />
    public partial class Databases : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "Database_AllowSchemaChanges",
                table: "Projects",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "Database_BackupFirst",
                table: "Projects",
                type: "INTEGER",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<string>(
                name: "Database_SchemaSource",
                table: "Projects",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<bool>(
                name: "Database_TrustServerCertificate",
                table: "Projects",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Database_AllowSchemaChanges",
                table: "Projects");

            migrationBuilder.DropColumn(
                name: "Database_BackupFirst",
                table: "Projects");

            migrationBuilder.DropColumn(
                name: "Database_SchemaSource",
                table: "Projects");

            migrationBuilder.DropColumn(
                name: "Database_TrustServerCertificate",
                table: "Projects");
        }
    }
}
