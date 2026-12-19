using Fulow.Infrastructure.Persistence.Context;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Fulow.Api.Migrations;

/// <summary>Prices of single models of an AI connection.</summary>
[DbContext(typeof(FulowDbContext))]
[Migration("20261219030000_AiModelPrices")]
public partial class _20261219030000_AiModelPrices : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
        => migrationBuilder.AddColumn<string>(name: "ModelPrices", table: "AiConnections", type: "jsonb", nullable: true);

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
        => migrationBuilder.DropColumn(name: "ModelPrices", table: "AiConnections");
}
