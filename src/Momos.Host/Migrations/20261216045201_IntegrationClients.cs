using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Momos.Host.Migrations;

/// <inheritdoc />
public partial class IntegrationClients : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "IntegrationClients",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Name = table.Column<string>(type: "text", nullable: false),
                TokenHash = table.Column<string>(type: "text", nullable: false),
                TokenIssuedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_IntegrationClients", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "IntegrationClientProjects",
            columns: table => new
            {
                IntegrationClientId = table.Column<Guid>(type: "uuid", nullable: false),
                ProjectId = table.Column<Guid>(type: "uuid", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_IntegrationClientProjects", x => new { x.IntegrationClientId, x.ProjectId });
                table.ForeignKey(
                    name: "FK_IntegrationClientProjects_IntegrationClients_IntegrationCli~",
                    column: x => x.IntegrationClientId,
                    principalTable: "IntegrationClients",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_IntegrationClientProjects_Projects_ProjectId",
                    column: x => x.ProjectId,
                    principalTable: "Projects",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_IntegrationClientProjects_ProjectId",
            table: "IntegrationClientProjects",
            column: "ProjectId");

        migrationBuilder.CreateIndex(
            name: "IX_IntegrationClients_TokenHash",
            table: "IntegrationClients",
            column: "TokenHash",
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "IntegrationClientProjects");

        migrationBuilder.DropTable(
            name: "IntegrationClients");
    }
}
