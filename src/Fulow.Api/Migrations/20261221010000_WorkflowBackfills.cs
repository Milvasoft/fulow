using Fulow.Infrastructure.Persistence.Context;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using System;

#nullable disable

namespace Fulow.Api.Migrations;

/// <summary>Backfills of workflows, and the time a run is for.</summary>
[DbContext(typeof(FulowDbContext))]
[Migration("20261221010000_WorkflowBackfills")]
public partial class _20261221010000_WorkflowBackfills : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTime>(name: "LogicalDate", table: "WorkflowRuns", type: "timestamp with time zone", nullable: true);
        migrationBuilder.AddColumn<Guid>(name: "BackfillId", table: "WorkflowRuns", type: "uuid", nullable: true);

        migrationBuilder.CreateIndex(name: "IX_WorkflowRuns_BackfillId", table: "WorkflowRuns", column: "BackfillId", filter: "\"BackfillId\" IS NOT NULL");

        migrationBuilder.CreateTable(
            name: "WorkflowBackfills",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                ProjectId = table.Column<int>(type: "integer", nullable: false),
                WorkflowId = table.Column<Guid>(type: "uuid", nullable: false),
                From = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                To = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                CronExpression = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                TimeZoneId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                MaxParallel = table.Column<int>(type: "integer", nullable: false),
                NewestFirst = table.Column<bool>(type: "boolean", nullable: false),
                StopOnFailure = table.Column<bool>(type: "boolean", nullable: false),
                Input = table.Column<string>(type: "jsonb", nullable: true),
                TotalSlots = table.Column<int>(type: "integer", nullable: false),
                StartedSlots = table.Column<int>(type: "integer", nullable: false),
                Cursor = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                Status = table.Column<byte>(type: "smallint", nullable: false),
                Error = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                CreatedBy = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                FinishedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_WorkflowBackfills", x => x.Id);
                table.ForeignKey(
                    name: "FK_WorkflowBackfills_Projects_ProjectId",
                    column: x => x.ProjectId,
                    principalTable: "Projects",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateIndex(name: "IX_WorkflowBackfills_ProjectId_WorkflowId_CreatedAt", table: "WorkflowBackfills", columns: ["ProjectId", "WorkflowId", "CreatedAt"]);
        migrationBuilder.CreateIndex(name: "IX_WorkflowBackfills_Status", table: "WorkflowBackfills", column: "Status");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "WorkflowBackfills");
        migrationBuilder.DropIndex(name: "IX_WorkflowRuns_BackfillId", table: "WorkflowRuns");
        migrationBuilder.DropColumn(name: "BackfillId", table: "WorkflowRuns");
        migrationBuilder.DropColumn(name: "LogicalDate", table: "WorkflowRuns");
    }
}
