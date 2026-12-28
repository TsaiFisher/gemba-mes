using Microsoft.EntityFrameworkCore;
using SmartFactory.MES.IntegrationTests.Flows;
using SmartFactory.MES.Models;
using SmartFactory.MES.Modules.INV.Models;
using SmartFactory.MES.Modules.INV.Services;
using SmartFactory.MES.Modules.PUR.Models;
using Xunit;

namespace SmartFactory.MES.IntegrationTests.INV
{
    /// <summary>
    /// 批號追溯地基第 2 步在**真 PostgreSQL** 上：過帳寫入的追溯鍵存得進去、作廢沖回帶回原異動的鍵。
    ///
    /// 單元測試 <c>InventoryPostingTraceKeyTests</c> 用 InMemory 把各種組合釘住；這裡補 InMemory 驗不到的：
    /// 作廢走 <c>AmbientTransaction</c> 與 <c>IgnoreQueryFilters</c> 讀原異動，交易與查詢過濾在真庫上才是真的。
    /// 掛在 FlowTestBase 上，結束時自動跑帳務不變量（孤兒過帳、借貸平衡等），確認帶鍵沒有破壞既有帳務。
    /// </summary>
    [Collection("Integration")]
    public class PostingTraceKeyIntegrationTests : FlowTestBase
    {
        protected override string Plant => "ZZTRKA1";

        private const string Mat = "FLOW-TRKA1-MAT";
        private const string Doc = "TRKA1-GR1";
        private static readonly DateOnly Day = new(2098, 12, 18);

        public PostingTraceKeyIntegrationTests(TestWebApplicationFactory factory) : base(factory)
        {
            ResetAsync((Mat, "追溯鍵整測料")).GetAwaiter().GetResult();
            using var scope = NewScope(out var db);
            // 異動的來源單據，否則收尾的孤兒過帳稽核會把它報成爛帳
            db.GoodsReceipts.Add(new GoodsReceipt
            {
                GoodsReceiptId = Doc, ReceiptDate = Day, SupplierCode = Supplier, TypeCode = "PI",
                CreatedBy = UserId, PlantId = Plant, CreatedByRoleId = RoleId,
                ApprovalStatus = DocumentApprovalStatus.Approved,
            });
            db.SaveChanges();
        }

        private async Task<List<StockMovement>> MovementsAsync()
        {
            using var scope = NewScope(out var db);
            return await db.StockMovements.IgnoreQueryFilters().AsNoTracking()
                .Where(m => m.PlantId == Plant && m.DocNo == Doc)
                .OrderBy(m => m.CreatedAt).ThenBy(m => m.Direction).ToListAsync();
        }

        [Fact]
        public async Task 過帳帶鍵存進真庫_作廢沖回帶回原異動的鍵_淨量歸零()
        {
            using (var scope = NewScope(out var db))
            {
                await using var tx = await db.Database.BeginTransactionAsync();
                await Svc<IInventoryPostingService>(scope).PostLineDetailAsync(new PostLineDetailRequest
                {
                    PlantId = Plant, DocNo = Doc, LineNo = 1, ProductCode = Mat, LocationCode = Loc, LotNo = "L-1",
                    Qty = 10m, TypeCode = "PI", TypeCategory = "Purchase", MovementDate = Day,
                    UomCode = Uom, StockUomCode = Uom, UnitPrice = 5m, CreatedBy = UserId,
                    // 空白前後綴：驗證正規化在真庫路徑上也生效
                    PartnerCode = $" {Supplier} ",
                    UpdateQtyPutAwayAsync      = _ => Task.CompletedTask,
                    CheckAllLinesCompleteAsync = () => Task.FromResult(true),
                    SetDocPosted               = () => { },
                });
                await db.SaveChangesAsync();
                await tx.CommitAsync();
            }

            var posted = Assert.Single(await MovementsAsync());
            Assert.Equal(Supplier, posted.PartnerCode);
            Assert.Null(posted.WorkOrderId);   // 採購收貨不屬於工單（D3）

            using (var scope = NewScope(out var db))
            {
                var gr = await db.GoodsReceipts.SingleAsync(g => g.GoodsReceiptId == Doc);
                await Svc<IInventoryPostingService>(scope).VoidDocAsync(new VoidDocRequest
                {
                    PlantId = Plant, DocNo = Doc, Reason = "追溯鍵整測", CreatedBy = UserId,
                    SetDocVoid = () => gr.Status = DocStatus.Void,
                });
                await db.SaveChangesAsync();
            }

            var all = await MovementsAsync();
            Assert.Equal(2, all.Count);
            var rev = Assert.Single(all, m => m.Direction == -1);
            Assert.Equal(Supplier, rev.PartnerCode);
            Assert.Null(rev.WorkOrderId);
            // 以往來對象分組的淨量歸零：追溯算「這家供應商的這批貨還剩多少」就是這樣算
            Assert.Equal(0m, all.Where(m => m.PartnerCode == Supplier).Sum(m => m.StockQty * m.Direction));
        }
    }
}
