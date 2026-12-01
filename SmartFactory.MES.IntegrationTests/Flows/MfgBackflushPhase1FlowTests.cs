using Microsoft.EntityFrameworkCore;
using SmartFactory.MES.Modules.ACT;
using SmartFactory.MES.Modules.ACT.Services;
using SmartFactory.MES.Modules.BAS.Models;
using SmartFactory.MES.Modules.INV.Models;
using SmartFactory.MES.Modules.INV.Services;
using SmartFactory.MES.Modules.MFG.Models;
using SmartFactory.MES.Modules.MFG.Services;
using Xunit;

namespace SmartFactory.MES.IntegrationTests.Flows
{
    /// <summary>
    /// 後沖第一期（2026-11-19，使用者裁決：缺料擋完工並列清單、報廢用料一併扣）。真過帳、真資料庫。
    ///
    /// 原本：①有批號管理的後沖料必然完工失敗（以空白批號扣）；②只從一個預設儲位扣，不夠就失敗且只報第一筆；
    /// ③扣料量依最後一道工序合格量，不良品用掉的料留在帳上。
    /// </summary>
    [Collection("Integration")]
    public class MfgBackflushPhase1FlowTests : FlowTestBase
    {
        protected override string Plant => "ZZBF1";

        private const string MatBf  = "FLOW-BF1-MAT";
        private const string MatBf2 = "FLOW-BF1-MAT2";
        private const string Fg     = "FLOW-BF1-FG";
        private const string Batch  = "FLOW-BF1-PB";
        private const string Wo     = "FLOW-BF1-WO";
        private const string Disp   = "FLOW-BF1-DP";
        private const string RawCat = "FLOW-BF1-CAT";

        private string Loc2 => $"{Plant}-LOC2";
        private static readonly DateOnly StockDate = new(2098, 2, 6);

        public MfgBackflushPhase1FlowTests(TestWebApplicationFactory factory) : base(factory)
            => ResetAllAsync().GetAwaiter().GetResult();

        private async Task ResetAllAsync()
        {
            await ResetAsync((MatBf, "後沖批號料"), (MatBf2, "後沖料二"), (Fg, "後沖成品"));
            using var scope = NewScope(out var db);
            await db.WorkOrderActualCosts.IgnoreQueryFilters().Where(c => c.PlantId == Plant).ExecuteDeleteAsync();
            await db.ProductionReports.IgnoreQueryFilters().Where(r => r.WorkOrderId == Wo).ExecuteDeleteAsync();
            await db.ProductionSessions.IgnoreQueryFilters().Where(x => x.WorkOrderId == Wo).ExecuteDeleteAsync();
            await db.WorkOrderMaterials.IgnoreQueryFilters().Where(m => m.WorkOrderId == Wo).ExecuteDeleteAsync();
            await db.Dispatches.IgnoreQueryFilters().Where(d => d.WorkOrderId == Wo).ExecuteDeleteAsync();
            await db.WorkOrderOperations.IgnoreQueryFilters().Where(o => o.WorkOrderId == Wo).ExecuteDeleteAsync();
            await db.WorkOrders.IgnoreQueryFilters().Where(w => w.WorkOrderId == Wo).ExecuteDeleteAsync();
            await db.ProductionBatches.IgnoreQueryFilters().Where(b => b.BatchId == Batch).ExecuteDeleteAsync();

            db.StorageLocations.Add(new StorageLocation { WhCode = Wh, LocationCode = Loc2, LocationName = "第二儲位" });
            if (!await db.ProductCategories.IgnoreQueryFilters().AnyAsync(c => c.CategoryCode == RawCat))
                db.ProductCategories.Add(new ProductCategory
                {
                    CategoryCode = RawCat, CategoryName = "後沖原料類別", CostMethod = CostMethod.MovingAverage,
                    IsActive = true, DefaultWarehouseCode = Wh, DefaultLocationCode = Loc,
                });
            await db.SaveChangesAsync();
            foreach (var code in new[] { MatBf, MatBf2 })
            {
                var p = await db.Products.IgnoreQueryFilters().SingleAsync(x => x.ProductCode == code);
                p.CategoryCode = RawCat;
                p.IsLotControlled = code == MatBf;   // 有批號管理
            }
            await db.SaveChangesAsync();
        }

        private async Task StockAsync(string product, string loc, string lot, decimal qty, decimal cost, int line)
        {
            using var scope = NewScope(out var db);
            await Svc<IInventoryPostingService>(scope).PostLineDetailAsync(new PostLineDetailRequest
            {
                PlantId = Plant, DocNo = "FLOW-BF1-OPEN", LineNo = line,
                ProductCode = product, LocationCode = loc, LotNo = lot,
                Qty = qty, TypeCode = "PI", TypeCategory = "Purchase",
                MovementDate = StockDate, UomCode = Uom, StockUomCode = Uom, UnitPrice = cost,
                UpdateQtyPutAwayAsync      = _ => Task.CompletedTask,
                CheckAllLinesCompleteAsync = () => Task.FromResult(true),
                SetDocPosted               = () => { },
            });
            await db.SaveChangesAsync();
        }

        /// <summary>工單 100，一道工序；合格 100、不良 <paramref name="ng"/>（不良品也吃料）。</summary>
        private async Task SeedCompletedWoAsync(decimal ng, params (string Product, decimal Required, int BomSeq)[] mats)
        {
            using var scope = NewScope(out var db);
            db.ProductionBatches.Add(new ProductionBatch
            {
                BatchId = Batch, MrpRunId = "FLOW-BF1-MRP", MrpRunLineSeq = 1,
                ProductCode = Fg, Quantity = 100m, PlantId = Plant, CreatedByRoleId = RoleId,
            });
            var wo = new WorkOrder
            {
                WorkOrderId = Wo, ProductionBatchId = Batch, ProductCode = Fg, RoutingId = "FLOW-BF1-RT",
                Quantity = 100m, Status = WorkOrderStatus.Completed, PlantId = Plant,
                PlannedStartDate = StockDate.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
                PlannedEndDate   = StockDate.AddDays(5).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
            };
            var op = new WorkOrderOperation { WorkOrderId = Wo, OperationSeq = 10, OperationName = "OP10", WorkCenterId = "FLOW-WCB", UnitTime = 1m };
            foreach (var (product, required, bomSeq) in mats)
                op.Materials.Add(new WorkOrderMaterial
                {
                    WorkOrderId = Wo, OperationSeq = 10, BomSeq = bomSeq, ProductCode = product,
                    RequiredQty = required, UomCode = Uom, IssueMethod = MaterialIssueMethod.Backflush,
                });
            wo.Operations.Add(op);
            db.WorkOrders.Add(wo);
            db.Dispatches.Add(new Dispatch
            {
                DispatchId = Disp, WorkOrderId = Wo, OperationSeq = 10, Quantity = 100m, QtyDone = 100m,
                Status = DispatchStatus.Closed, PlantId = Plant,
            });
            db.ProductionSessions.Add(new ProductionSession
            {
                SessionId = "FLOW-BF1-S1", DispatchId = Disp, WorkOrderId = Wo, Status = ProductionSessionStatus.Closed,
                StartAt = DateTime.UtcNow.AddHours(-2), OperatorId = UserId, PlantId = Plant,
            });
            db.ProductionReports.Add(new ProductionReport
            {
                ReportId = "FLOW-BF1-R1", SessionId = "FLOW-BF1-S1", DispatchId = Disp, WorkOrderId = Wo,
                QtyOk = 100m, QtyNg = ng, PlantId = Plant,
            });
            await db.SaveChangesAsync();
        }

        [Fact]
        public async Task 批號料跨儲位扣_含不良品用料_帳實一致()
        {
            // 每個成品 2 個料；合格 100＋不良 10＝投入 110 → 扣 220（原本只扣 200）
            await StockAsync(MatBf, Loc,  "LOT-A", 150m, 10m, 1);   // 預設儲位
            await StockAsync(MatBf, Loc2, "LOT-B", 100m, 10m, 2);
            await SeedCompletedWoAsync(ng: 10m, (MatBf, 200m, 1));

            using (var scope = NewScope(out _))
                await Svc<IProductionCompletionService>(scope).CompleteAsync(Wo, Plant, Wh, Loc);

            using (var scope = NewScope(out var db))
            {
                var picks = await db.StockMovements.IgnoreQueryFilters().AsNoTracking()
                    .Where(m => m.DocNo == Wo + "-BF")
                    .OrderBy(m => m.DocLineNo)
                    .Select(m => new { m.LocationCode, m.LotNo, m.StockQty })
                    .ToListAsync();
                Assert.Equal(2, picks.Count);
                Assert.Equal((Loc, "LOT-A", 150m), (picks[0].LocationCode, picks[0].LotNo, picks[0].StockQty));   // 預設儲位先扣光
                Assert.Equal((Loc2, "LOT-B", 70m), (picks[1].LocationCode, picks[1].LotNo, picks[1].StockQty));   // 再跨儲位補

                var left = await db.Inventories.IgnoreQueryFilters()
                    .Where(i => i.PlantId == Plant && i.ProductCode == MatBf).SumAsync(i => i.QtyOnHand);
                Assert.Equal(30m, left);

                var mat = await db.WorkOrderMaterials.IgnoreQueryFilters().SingleAsync(m => m.WorkOrderId == Wo);
                Assert.Equal(220m, mat.IssuedQty);

                await AssertEveryEntryBalancedAsync(db, Plant);
                var audit = Svc<IDataAuditService>(scope);
                Assert.Empty(await audit.AuditBackflushConsumptionAsync(Plant));   // 稽核與完工同一算式
                Assert.Empty(await audit.AuditJournalBalanceAsync(Plant));
            }
        }

        [Fact]
        public async Task 後沖料不足_擋下完工並列出全部缺料_什麼都沒動()
        {
            await StockAsync(MatBf,  Loc, "LOT-A", 50m, 10m, 1);    // 需 200，只有 50
            await StockAsync(MatBf2, Loc, "",      10m, 10m, 2);    // 需 100，只有 10
            await SeedCompletedWoAsync(ng: 0m, (MatBf, 200m, 1), (MatBf2, 100m, 2));

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                using var scope = NewScope(out _);
                await Svc<IProductionCompletionService>(scope).CompleteAsync(Wo, Plant, Wh, Loc);
            });
            Assert.Contains(MatBf, ex.Message);    // 兩項都列出來，不是只報第一筆
            Assert.Contains(MatBf2, ex.Message);

            using (var scope = NewScope(out var db))
            {
                Assert.False(await db.StockMovements.IgnoreQueryFilters()
                    .AnyAsync(m => m.DocNo == Wo + "-BF" || (m.DocNo == Wo && m.TypeCode == "IT")));
                Assert.False(await db.Inventories.IgnoreQueryFilters().AnyAsync(i => i.PlantId == Plant && i.ProductCode == Fg && i.QtyOnHand != 0m));
                var wo = await db.WorkOrders.IgnoreQueryFilters().SingleAsync(w => w.WorkOrderId == Wo);
                Assert.Equal(WorkOrderStatus.Completed, wo.Status);   // 仍待入庫，補料後可重試
            }
        }
    }
}
