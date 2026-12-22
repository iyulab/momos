using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Momos.Host.Migrations;

/// <inheritdoc />
public partial class WorkerIdentity : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "ClaimedBy",
            table: "InspectionRequests",
            type: "text",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "Workers",
            columns: table => new
            {
                Name = table.Column<string>(type: "text", nullable: false),
                Version = table.Column<string>(type: "text", nullable: false),
                ProtocolVersion = table.Column<int>(type: "integer", nullable: false),
                Repositories = table.Column<List<string>>(type: "text[]", nullable: false),
                Origins = table.Column<List<string>>(type: "text[]", nullable: false),
                LastSeenAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Workers", x => x.Name);
            });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "Workers");

        migrationBuilder.DropColumn(
            name: "ClaimedBy",
            table: "InspectionRequests");
    }
}
