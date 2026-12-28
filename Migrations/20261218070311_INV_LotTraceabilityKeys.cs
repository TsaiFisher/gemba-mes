using Microsoft.EntityFrameworkCore.Migrations;
using SmartFactory.MES.Models;

#nullable disable

namespace SmartFactory.MES.Migrations
{
    /// <summary>
    /// 批號追溯地基第 1 步（lot-traceability-a1.md §5）：
    /// StockMovement 加 WorkOrderId／PartnerCode 兩個追溯鍵、GoodsReceiptLine 加 SupplierLotNo、
    /// 兩個查詢索引，並寫入追溯起始時間 trace_start_utc。
    /// 舊資料**刻意不回填**（future-outlook-2027.md §9 #3 裁決），追溯結果以起始時間標示不完整範圍。
    /// </summary>
    public partial class INV_LotTraceabilityKeys : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "PartnerCode",
                table: "StockMovements",
                type: "character varying(50)",
                maxLength: 50,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "WorkOrderId",
                table: "StockMovements",
                type: "character varying(50)",
                maxLength: 50,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SupplierLotNo",
                table: "GoodsReceiptLines",
                type: "character varying(50)",
                maxLength: 50,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_StockMovements_PlantId_ProductCode_LotNo",
                table: "StockMovements",
                columns: new[] { "PlantId", "ProductCode", "LotNo" });

            migrationBuilder.CreateIndex(
                name: "IX_StockMovements_WorkOrderId",
                table: "StockMovements",
                column: "WorkOrderId",
                filter: "\"WorkOrderId\" IS NOT NULL");

            // 追溯起始時間：鍵已存在就不動（重跑或重建環境時不可把起始時間往後移）
            migrationBuilder.Sql(LotTraceabilitySeedSql.InsertTraceStartUtc);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(LotTraceabilitySeedSql.DeleteTraceStartUtc);

            migrationBuilder.DropIndex(
                name: "IX_StockMovements_PlantId_ProductCode_LotNo",
                table: "StockMovements");

            migrationBuilder.DropIndex(
                name: "IX_StockMovements_WorkOrderId",
                table: "StockMovements");

            migrationBuilder.DropColumn(
                name: "PartnerCode",
                table: "StockMovements");

            migrationBuilder.DropColumn(
                name: "WorkOrderId",
                table: "StockMovements");

            migrationBuilder.DropColumn(
                name: "SupplierLotNo",
                table: "GoodsReceiptLines");
        }
    }
}
