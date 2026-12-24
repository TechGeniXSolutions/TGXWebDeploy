using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DeployAgent.Infrastructure.Storage.Migrations
{
    /// <inheritdoc />
    public partial class InitialCreate : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "AppSettings",
                columns: table => new
                {
                    Key = table.Column<string>(type: "TEXT", nullable: false),
                    Value = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AppSettings", x => x.Key);
                });

            migrationBuilder.CreateTable(
                name: "Targets",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Kind = table.Column<string>(type: "TEXT", nullable: false),
                    Host = table.Column<string>(type: "TEXT", nullable: false, collation: "NOCASE"),
                    WinRmPort = table.Column<int>(type: "INTEGER", nullable: false),
                    UseHttps = table.Column<bool>(type: "INTEGER", nullable: false),
                    AllowUntrustedCertificate = table.Column<bool>(type: "INTEGER", nullable: false),
                    CredentialReference = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Targets", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Projects",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Name = table.Column<string>(type: "TEXT", nullable: false, collation: "NOCASE"),
                    TargetId = table.Column<int>(type: "INTEGER", nullable: false),
                    BackendSiteName = table.Column<string>(type: "TEXT", nullable: false),
                    FrontendSiteName = table.Column<string>(type: "TEXT", nullable: false),
                    BackendProtocol = table.Column<string>(type: "TEXT", nullable: false),
                    BackendPort = table.Column<int>(type: "INTEGER", nullable: false),
                    FrontendProtocol = table.Column<string>(type: "TEXT", nullable: false),
                    FrontendPort = table.Column<int>(type: "INTEGER", nullable: false),
                    PublicHost = table.Column<string>(type: "TEXT", nullable: false),
                    InstallRoot = table.Column<string>(type: "TEXT", nullable: false),
                    HealthPath = table.Column<string>(type: "TEXT", nullable: true),
                    ReleasesToKeep = table.Column<int>(type: "INTEGER", nullable: false),
                    PersistentFolders = table.Column<string>(type: "TEXT", nullable: false),
                    ApiUrlStrategy = table.Column<string>(type: "TEXT", nullable: false),
                    CorsOriginKey = table.Column<string>(type: "TEXT", nullable: false),
                    Database_Mode = table.Column<string>(type: "TEXT", nullable: false),
                    Database_Schema = table.Column<string>(type: "TEXT", nullable: false),
                    Database_AdminServer = table.Column<string>(type: "TEXT", nullable: true),
                    Database_RuntimeServer = table.Column<string>(type: "TEXT", nullable: true),
                    Database_DatabaseName = table.Column<string>(type: "TEXT", nullable: true),
                    Database_RuntimeAuthentication = table.Column<string>(type: "TEXT", nullable: false),
                    Database_RuntimeLogin = table.Column<string>(type: "TEXT", nullable: true),
                    Database_AdminCredentialReference = table.Column<string>(type: "TEXT", nullable: true),
                    Database_RuntimeCredentialReference = table.Column<string>(type: "TEXT", nullable: true),
                    Database_ConnectionStringKey = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Projects", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Projects_Targets_TargetId",
                        column: x => x.TargetId,
                        principalTable: "Targets",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "Deployments",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    ProjectId = table.Column<int>(type: "INTEGER", nullable: false),
                    Version = table.Column<string>(type: "TEXT", nullable: false),
                    StartedUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    EndedUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    Status = table.Column<string>(type: "TEXT", nullable: false),
                    WindowsUser = table.Column<string>(type: "TEXT", nullable: false),
                    BackendReleasePath = table.Column<string>(type: "TEXT", nullable: true),
                    FrontendReleasePath = table.Column<string>(type: "TEXT", nullable: true),
                    SettingsSnapshot = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Deployments", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Deployments_Projects_ProjectId",
                        column: x => x.ProjectId,
                        principalTable: "Projects",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ProjectSettings",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    ProjectId = table.Column<int>(type: "INTEGER", nullable: false),
                    Key = table.Column<string>(type: "TEXT", nullable: false, collation: "NOCASE"),
                    IsSecret = table.Column<bool>(type: "INTEGER", nullable: false),
                    Value = table.Column<string>(type: "TEXT", nullable: true),
                    SecretReference = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProjectSettings", x => x.Id);
                    table.CheckConstraint("CK_ProjectSettings_SecretHasNoValue", "NOT IsSecret OR Value IS NULL");
                    table.ForeignKey(
                        name: "FK_ProjectSettings_Projects_ProjectId",
                        column: x => x.ProjectId,
                        principalTable: "Projects",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "DeploymentLogs",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    DeploymentId = table.Column<int>(type: "INTEGER", nullable: false),
                    TimestampUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    Level = table.Column<string>(type: "TEXT", nullable: false),
                    Message = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DeploymentLogs", x => x.Id);
                    table.ForeignKey(
                        name: "FK_DeploymentLogs_Deployments_DeploymentId",
                        column: x => x.DeploymentId,
                        principalTable: "Deployments",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "DeploymentSteps",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    DeploymentId = table.Column<int>(type: "INTEGER", nullable: false),
                    Order = table.Column<int>(type: "INTEGER", nullable: false),
                    StepId = table.Column<string>(type: "TEXT", nullable: false),
                    Title = table.Column<string>(type: "TEXT", nullable: false),
                    Status = table.Column<string>(type: "TEXT", nullable: false),
                    DurationMilliseconds = table.Column<long>(type: "INTEGER", nullable: true),
                    Error = table.Column<string>(type: "TEXT", nullable: true),
                    UndoState = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DeploymentSteps", x => x.Id);
                    table.ForeignKey(
                        name: "FK_DeploymentSteps_Deployments_DeploymentId",
                        column: x => x.DeploymentId,
                        principalTable: "Deployments",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ManagedResources",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    TargetId = table.Column<int>(type: "INTEGER", nullable: false),
                    ProjectId = table.Column<int>(type: "INTEGER", nullable: true),
                    CreatedByDeploymentId = table.Column<int>(type: "INTEGER", nullable: true),
                    Type = table.Column<string>(type: "TEXT", nullable: false),
                    Scope = table.Column<string>(type: "TEXT", nullable: false, collation: "NOCASE"),
                    Name = table.Column<string>(type: "TEXT", nullable: false, collation: "NOCASE"),
                    CreatedUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ManagedResources", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ManagedResources_Deployments_CreatedByDeploymentId",
                        column: x => x.CreatedByDeploymentId,
                        principalTable: "Deployments",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_ManagedResources_Projects_ProjectId",
                        column: x => x.ProjectId,
                        principalTable: "Projects",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_ManagedResources_Targets_TargetId",
                        column: x => x.TargetId,
                        principalTable: "Targets",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_DeploymentLogs_DeploymentId",
                table: "DeploymentLogs",
                column: "DeploymentId");

            migrationBuilder.CreateIndex(
                name: "IX_Deployments_ProjectId_StartedUtc",
                table: "Deployments",
                columns: new[] { "ProjectId", "StartedUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_DeploymentSteps_DeploymentId_Order",
                table: "DeploymentSteps",
                columns: new[] { "DeploymentId", "Order" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ManagedResources_CreatedByDeploymentId",
                table: "ManagedResources",
                column: "CreatedByDeploymentId");

            migrationBuilder.CreateIndex(
                name: "IX_ManagedResources_ProjectId",
                table: "ManagedResources",
                column: "ProjectId");

            migrationBuilder.CreateIndex(
                name: "IX_ManagedResources_TargetId_Type_Scope_Name",
                table: "ManagedResources",
                columns: new[] { "TargetId", "Type", "Scope", "Name" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Projects_Name",
                table: "Projects",
                column: "Name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Projects_TargetId",
                table: "Projects",
                column: "TargetId");

            migrationBuilder.CreateIndex(
                name: "IX_ProjectSettings_ProjectId_Key",
                table: "ProjectSettings",
                columns: new[] { "ProjectId", "Key" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Targets_Kind_Host_WinRmPort_UseHttps",
                table: "Targets",
                columns: new[] { "Kind", "Host", "WinRmPort", "UseHttps" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AppSettings");

            migrationBuilder.DropTable(
                name: "DeploymentLogs");

            migrationBuilder.DropTable(
                name: "DeploymentSteps");

            migrationBuilder.DropTable(
                name: "ManagedResources");

            migrationBuilder.DropTable(
                name: "ProjectSettings");

            migrationBuilder.DropTable(
                name: "Deployments");

            migrationBuilder.DropTable(
                name: "Projects");

            migrationBuilder.DropTable(
                name: "Targets");
        }
    }
}
