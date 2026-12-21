using Fulow.Infrastructure.Persistence.Context;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using System;

#nullable disable

namespace Fulow.Api.Migrations;

/// <summary>Data assets that workflow steps write, and their materializations.</summary>
[DbContext(typeof(FulowDbContext))]
[Migration("20261221040000_DataAssets")]
public partial class _20261221040000_DataAssets : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "DataAssets",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                ProjectId = table.Column<int>(type: "integer", nullable: false),
                Key = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                LastMaterializedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_DataAssets", x => x.Id);
                table.ForeignKey(
                    name: "FK_DataAssets_Projects_ProjectId",
                    column: x => x.ProjectId,
                    principalTable: "Projects",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(name: "IX_DataAssets_ProjectId_Key", table: "DataAssets", columns: ["ProjectId", "Key"], unique: true);

        migrationBuilder.CreateTable(
            name: "DataAssetMaterializations",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                ProjectId = table.Column<int>(type: "integer", nullable: false),
                AssetId = table.Column<Guid>(type: "uuid", nullable: false),
                AssetKey = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                WorkflowId = table.Column<Guid>(type: "uuid", nullable: false),
                RunId = table.Column<Guid>(type: "uuid", nullable: false),
                StepId = table.Column<Guid>(type: "uuid", nullable: false),
                StepKey = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                StepRunId = table.Column<Guid>(type: "uuid", nullable: true),
                LogicalDate = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                MaterializedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                RowCount = table.Column<long>(type: "bigint", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_DataAssetMaterializations", x => x.Id);
                table.ForeignKey(
                    name: "FK_DataAssetMaterializations_DataAssets_AssetId",
                    column: x => x.AssetId,
                    principalTable: "DataAssets",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(name: "IX_DataAssetMaterializations_AssetId_MaterializedAt", table: "DataAssetMaterializations", columns: ["AssetId", "MaterializedAt"]);
        migrationBuilder.CreateIndex(name: "IX_DataAssetMaterializations_ProjectId_MaterializedAt", table: "DataAssetMaterializations", columns: ["ProjectId", "MaterializedAt"]);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "DataAssetMaterializations");
        migrationBuilder.DropTable(name: "DataAssets");
    }
}
