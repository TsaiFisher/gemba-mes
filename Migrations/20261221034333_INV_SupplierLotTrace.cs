using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SmartFactory.MES.Migrations
{
    /// <summary>
    /// 批號追溯 A1 第 8 步（lot-traceability-a1.md F5、§10.8）：上架明細加 SupplierLotNo（一筆收貨明細分批上架時，
    /// 各自記供應商的批號），收貨明細與上架明細的供應商批號各一個部分索引（只收有值的列）。
    /// 收貨明細的 SupplierLotNo 欄位已在第 1 步建立。沒有回填語句。
    /// </summary>
    public partial class INV_SupplierLotTrace : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "SupplierLotNo",
                table: "GoodsReceiptLocationDetails",
                type: "character varying(50)",
                maxLength: 50,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_GoodsReceiptLocationDetails_SupplierLotNo",
                table: "GoodsReceiptLocationDetails",
                column: "SupplierLotNo",
                filter: "\"SupplierLotNo\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_GoodsReceiptLines_SupplierLotNo",
                table: "GoodsReceiptLines",
                column: "SupplierLotNo",
                filter: "\"SupplierLotNo\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_GoodsReceiptLocationDetails_SupplierLotNo",
                table: "GoodsReceiptLocationDetails");

            migrationBuilder.DropIndex(
                name: "IX_GoodsReceiptLines_SupplierLotNo",
                table: "GoodsReceiptLines");

            migrationBuilder.DropColumn(
                name: "SupplierLotNo",
                table: "GoodsReceiptLocationDetails");
        }
    }
}
