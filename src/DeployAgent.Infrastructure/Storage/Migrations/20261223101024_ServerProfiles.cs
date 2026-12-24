using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DeployAgent.Infrastructure.Storage.Migrations
{
    /// <inheritdoc />
    public partial class ServerProfiles : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Name",
                table: "Targets",
                type: "TEXT",
                nullable: false,
                defaultValue: "",
                collation: "NOCASE");

            // Until now a server had no name of its own. Use its address, and add the port where that is not unique.
            migrationBuilder.Sql(
                """
                UPDATE Targets SET Name = CASE
                    WHEN Kind = 'Local' THEN 'This computer'
                    WHEN (SELECT COUNT(*) FROM Targets AS other WHERE other.Kind = 'Remote' AND other.Host = Targets.Host) = 1 THEN Host
                    ELSE Host || ' ' || WinRmPort || CASE WHEN UseHttps THEN ' HTTPS' ELSE ' HTTP' END
                END;
                """);

            migrationBuilder.CreateIndex(
                name: "IX_Targets_Kind_Name",
                table: "Targets",
                columns: new[] { "Kind", "Name" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Targets_Kind_Name",
                table: "Targets");

            migrationBuilder.DropColumn(
                name: "Name",
                table: "Targets");
        }
    }
}
