using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Momos.Host.Migrations;

/// <inheritdoc />
public partial class ExamResults : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "Measurements",
            table: "ExamRuns",
            type: "jsonb",
            nullable: false,
            defaultValue: "[]");

        migrationBuilder.CreateTable(
            name: "ExamResults",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                ExamRunId = table.Column<Guid>(type: "uuid", nullable: false),
                AxisKey = table.Column<string>(type: "text", nullable: false),
                Verdict = table.Column<string>(type: "text", nullable: false),
                Count = table.Column<int>(type: "integer", nullable: false),
                Reason = table.Column<string>(type: "text", nullable: true),
                Evidence = table.Column<string>(type: "jsonb", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ExamResults", x => x.Id);
                table.ForeignKey(
                    name: "FK_ExamResults_ExamRuns_ExamRunId",
                    column: x => x.ExamRunId,
                    principalTable: "ExamRuns",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "FollowUps",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                ExamRunId = table.Column<Guid>(type: "uuid", nullable: false),
                Key = table.Column<string>(type: "text", nullable: false),
                AxisKey = table.Column<string>(type: "text", nullable: false),
                RuleId = table.Column<string>(type: "text", nullable: false),
                Severity = table.Column<string>(type: "text", nullable: false),
                Grade = table.Column<string>(type: "text", nullable: false),
                Statement = table.Column<string>(type: "text", nullable: true),
                Locations = table.Column<string>(type: "jsonb", nullable: false),
                LocationCount = table.Column<int>(type: "integer", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_FollowUps", x => x.Id);
                table.ForeignKey(
                    name: "FK_FollowUps_ExamRuns_ExamRunId",
                    column: x => x.ExamRunId,
                    principalTable: "ExamRuns",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_ExamResults_ExamRunId_AxisKey",
            table: "ExamResults",
            columns: new[] { "ExamRunId", "AxisKey" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_FollowUps_ExamRunId_Key",
            table: "FollowUps",
            columns: new[] { "ExamRunId", "Key" },
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "ExamResults");

        migrationBuilder.DropTable(
            name: "FollowUps");

        migrationBuilder.DropColumn(
            name: "Measurements",
            table: "ExamRuns");
    }
}
