using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using SmartFactory.MES.Data;
using SmartFactory.MES.IntegrationTests.Flows;
using SmartFactory.MES.Modules.INV.Models;
using SmartFactory.MES.Modules.INV.Services;
using SmartFactory.MES.Services;
using Xunit;

namespace SmartFactory.MES.IntegrationTests.INV
{
    /// <summary>
    /// 移動平均成本是「廠別＋品號」層級的一個數，卻寫在每一筆庫存列上（2026-11-24 外部評估第二輪）。
    ///
    /// <para>入庫重算均價時，讀全廠同品號的在手量與單價、算出新均價、再把同廠同品號所有列一起改掉。
    /// 兩筆同品號的入庫同時發生時，兩邊都在對方提交前讀到舊狀態：</para>
    /// <list type="bullet">
    /// <item>都是新儲位（新增列）→ 沒有任何一列被兩邊同時更新，樂觀鎖不會觸發，
    ///   於是同一品號在兩個儲位留下兩個不同單價——存貨評價、出庫成本從此看你從哪個儲位出。</item>
    /// <item>已有舊列 → 兩邊都去改那一列，後到的撞樂觀鎖（使用者看到「資料已被其他人修改」），資料沒錯但是假衝突。</item>
    /// </list>
    /// <para>這裡用真的兩條連線、兩筆同時進行的入庫重現第一種；存檔前刻意延遲，確保兩邊的讀取都落在對方提交之前。</para>
    /// </summary>
    [Collection("Integration")]
    public class MovingAverageConcurrencyTests : FlowTestBase
    {
        protected override string Plant => "ZZMACC";

        private const string Mat = "FLOW-MACC-MAT";
        private string Loc2 => $"{Plant}-LOC2";
        private static readonly DateOnly Day = new(2098, 10, 5);

        public MovingAverageConcurrencyTests(TestWebApplicationFactory factory) : base(factory)
        {
            ResetAsync((Mat, "均價併發整測料")).GetAwaiter().GetResult();
            using var scope = NewScope(out var db);
            db.StorageLocations.Add(new SmartFactory.MES.Modules.BAS.Models.StorageLocation
                { WhCode = Wh, LocationCode = Loc2, LocationName = "均價併發整測儲位二" });
            // 異動的來源單據（否則流程結束的帳務不變量會判成孤兒異動）
            foreach (var id in new[] { "MACC-A", "MACC-B" })
                db.GoodsReceipts.Add(new SmartFactory.MES.Modules.PUR.Models.GoodsReceipt
                {
                    GoodsReceiptId = id, ReceiptDate = Day, SupplierCode = Supplier, TypeCode = "PI",
                    CreatedBy = UserId, PlantId = Plant, CreatedByRoleId = RoleId,
                    ApprovalStatus = SmartFactory.MES.Models.DocumentApprovalStatus.Approved,
                });
            db.SaveChanges();
        }

        /// <summary>
        /// 同品號、兩個新儲位、同時入庫（10 @ 10、10 @ 20）：全廠均價應為 15，兩個儲位的單價必須一致。
        /// </summary>
        [Fact]
        public async Task ConcurrentReceipts_IntoTwoNewLocations_KeepOnePlantLevelAverage()
        {
            var delay = new DelayInventoryInsert(Mat, TimeSpan.FromMilliseconds(600));
            using var app = Factory.WithWebHostBuilder(b =>
                b.ConfigureServices(s => s.AddScoped<IModuleSaveChangesInterceptor>(_ => delay)));

            async Task ReceiveAsync(string docNo, string location, decimal price)
            {
                using var scope = app.Services.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                db.CurrentPlantId = Plant;
                db.CurrentRoleId  = RoleId;
                // 比照實際呼叫端（進貨單確認等）：交易包住「過帳＋之後那次存檔」——在手量是過帳服務回來後才存
                await using var tx = await db.Database.BeginTransactionAsync();
                await scope.ServiceProvider.GetRequiredService<IInventoryPostingService>().PostLineDetailAsync(new PostLineDetailRequest
                {
                    PlantId = Plant, DocNo = docNo, LineNo = 1, ProductCode = Mat,
                    LocationCode = location, LotNo = "", Qty = 10m,
                    TypeCode = "PI", TypeCategory = "Purchase", MovementDate = Day,
                    PartnerCode = Supplier,   // 與真實上架入口一致：收貨異動帶供應商（批號追溯鍵，FlowTestBase 收尾會驗）
                    UomCode = Uom, StockUomCode = Uom, UnitPrice = price,
                    UpdateQtyPutAwayAsync      = _ => Task.CompletedTask,
                    CheckAllLinesCompleteAsync = () => Task.FromResult(true),
                    SetDocPosted               = () => { },
                });
                await db.SaveChangesAsync();
                await tx.CommitAsync();
            }

            await Task.WhenAll(ReceiveAsync("MACC-A", Loc, 10m), ReceiveAsync("MACC-B", Loc2, 20m));
            Assert.True(delay.Count >= 2, $"延遲只觸發 {delay.Count} 次——兩筆入庫沒有都走到存檔，本測試沒驗到併發");

            using var verify = NewScope(out var vdb);
            var rows = await vdb.Inventories.IgnoreQueryFilters().AsNoTracking()
                .Where(i => i.PlantId == Plant && i.ProductCode == Mat)
                .OrderBy(i => i.LocationCode).ToListAsync();
            Assert.Equal(2, rows.Count);
            Assert.Equal(20m, rows.Sum(r => r.QtyOnHand));
            Assert.All(rows, r => Assert.Equal(15m, Math.Round(r.UnitCost, 4)));
        }

        /// <summary>本品號的庫存列要新增時，存檔前停一下，讓另一筆入庫有時間在本筆提交前讀到舊狀態。</summary>
        private sealed class DelayInventoryInsert(string productCode, TimeSpan wait) : SaveChangesInterceptor, IModuleSaveChangesInterceptor
        {
            private int _count;
            public int Count => _count;

            public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
                DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
            {
                if (eventData.Context?.ChangeTracker.Entries<Inventory>()
                        .Any(e => e.State == EntityState.Added && e.Entity.ProductCode == productCode) == true)
                {
                    Interlocked.Increment(ref _count);
                    await Task.Delay(wait, cancellationToken);
                }
                return result;
            }
        }
    }
}
