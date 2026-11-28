using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FuelTrack.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddGeneratorIdToOilTransaction : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "GeneratorId",
                table: "OilTransactions",
                type: "int",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_OilTransactions_GeneratorId",
                table: "OilTransactions",
                column: "GeneratorId");

            migrationBuilder.AddForeignKey(
                name: "FK_OilTransactions_Generators_GeneratorId",
                table: "OilTransactions",
                column: "GeneratorId",
                principalTable: "Generators",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_OilTransactions_Generators_GeneratorId",
                table: "OilTransactions");

            migrationBuilder.DropIndex(
                name: "IX_OilTransactions_GeneratorId",
                table: "OilTransactions");

            migrationBuilder.DropColumn(
                name: "GeneratorId",
                table: "OilTransactions");
        }
    }
}
