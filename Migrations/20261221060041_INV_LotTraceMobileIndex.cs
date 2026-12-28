using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SmartFactory.MES.Migrations
{
    /// <summary>
    /// 批號追溯 A1 第 9 步（lot-traceability-a1.md §10.9）：手機追溯摘要掃批號標籤時不知道品號，
    /// 以 (PlantId, LotNo) 找品號。部分索引排除未管控批號（空字串）。只建索引，沒有資料變動。
    /// </summary>
    public partial class INV_LotTraceMobileIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_StockMovements_PlantId_LotNo",
                table: "StockMovements",
                columns: new[] { "PlantId", "LotNo" },
                filter: "\"LotNo\" <> ''");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_StockMovements_PlantId_LotNo",
                table: "StockMovements");
        }
    }
}
