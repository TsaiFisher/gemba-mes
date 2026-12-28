using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using SmartFactory.MES.Api.Mobile;
using SmartFactory.MES.Data;
using SmartFactory.MES.Models;
using SmartFactory.MES.Modules.ACT.Services;
using SmartFactory.MES.Modules.BAS.Models;
using SmartFactory.MES.Modules.BAS.Services;
using SmartFactory.MES.Modules.FIN.Services;
using SmartFactory.MES.Modules.INV.Controllers;
using SmartFactory.MES.Modules.INV.Models;
using SmartFactory.MES.Modules.INV.Services;
using SmartFactory.MES.Modules.INV.Services.LotTrace;
using SmartFactory.MES.Modules.MFG.Models;
using SmartFactory.MES.Modules.MFG.Services;
using SmartFactory.MES.Modules.ORD.Controllers;
using SmartFactory.MES.Modules.ORD.Models;
using SmartFactory.MES.Modules.ORD.ViewModels;
using SmartFactory.MES.Modules.PUR.Controllers;
using SmartFactory.MES.Modules.PUR.Models;
using SmartFactory.MES.Modules.PUR.Services;
using SmartFactory.MES.Modules.PUR.ViewModels;
using SmartFactory.MES.Services;
using Xunit;

namespace SmartFactory.MES.IntegrationTests.Flows
{
    /// <summary>
    /// 批號追溯 A1 第 3 步（lot-traceability-a1.md §D3、§6.2）：<b>每一個真實的過帳入口</b>都要把追溯鍵帶對。
    ///
    /// <para>第 2 步的測試直接呼叫過帳服務，證明的是「請求帶了鍵就會寫進去」；這裡證明的是
    /// 「使用者按下按鈕時，呼叫端真的有帶」。所以每一步都走真正的 Controller／Service 入口，
    /// 不直接呼叫 <see cref="IInventoryPostingService"/>——直接呼叫等於把要驗的那段跳過去
    /// （O2CShipmentReturnFlowTests 的教訓）。</para>
    ///
    /// <para>一條鏈跑兩次：簡化模式（桌機確認即過帳）與完整倉儲模式（確認後經倉儲 API 上架／揀貨才過帳，
    /// 即手機作業那條路）。D3 表明寫「行動 API 必須和桌機一起改」，兩條路各自漏填都要紅。</para>
    ///
    /// 鏈：採購收貨 → 採購退貨 → 半成品工單（發料、退料、完工）→ 成品工單（發半成品、後沖原料、分箱完工兩批）
    ///     → 委外（庫存委外發料單、工單委外發料單、委外收回）→ 出貨 → 部分銷退。
    /// </summary>
    [Collection("Integration")]
    public class LotTraceabilityKeyFlowTests : FlowTestBase
    {
        protected override string Plant => "ZZTRKFLOW";

        private const string Rm    = "FLOW-TRK-RM";     // 原料：採購進來
        private const string Semi  = "FLOW-TRK-SEMI";   // 半成品：工單 A 產出、工單 B 投入；也是委外加工品
        private const string Fg    = "FLOW-TRK-FG";     // 成品：工單 B 分箱產出、出貨
        private const string Cat   = "FLOW-TRK-CAT";
        private const string Po    = "FLOW-TRK-PO";
        private const string So    = "FLOW-TRK-SO";
        private const string WoA   = "FLOW-TRK-WOA";    // 半成品工單
        private const string WoB   = "FLOW-TRK-WOB";    // 成品工單
        private const string WoOs  = "FLOW-TRK-WOOS";   // 委外工單
        private const string Opo   = "FLOW-TRK-OPO";
        private const string OsRt  = "FLOW-TRK-RT";
        private const string SemiLot = "FLOW-TRK-SEMI-L1";
        private const string RmLot   = "FLOW-TRK-RM-L1";   // 生產用的原料批；委外用另一張收貨單的未管控批號（空字串）
        // 第 8 步（F5）：原料批的供應商批號。簡化模式填在收貨明細；完整模式收貨明細填 DeskSupLot、上架時另填 SupLot（上架明細優先）
        private const string SupLot     = "FLOW-TRK-SL1";
        private const string DeskSupLot = "FLOW-TRK-SL-DESK";
        private const decimal Price  = 10m;
        private static readonly DateOnly D = new(2094, 4, 10);

        private bool _full;
        private MaterialSlipDriver Slips => new(Factory, Plant, RoleId);

        public LotTraceabilityKeyFlowTests(TestWebApplicationFactory factory) : base(factory)
            => ResetAllAsync().GetAwaiter().GetResult();

        private static readonly string[] Wos = { WoA, WoB, WoOs };

        private async Task ResetAllAsync()
        {
            using (var scope = NewScope(out var db))
            {
                // FlowTestBase 只清進銷存與帳務；製造與委外的單據由本類別自己清（同 OutsourceLedgerModelTests）
                var slipIds = await db.MaterialSlips.IgnoreQueryFilters().Where(s => s.PlantId == Plant).Select(s => s.SlipId).ToListAsync();
                await db.MaterialSlipLines.IgnoreQueryFilters().Where(l => slipIds.Contains(l.SlipId)).ExecuteDeleteAsync();
                await db.MaterialSlips.IgnoreQueryFilters().Where(s => s.PlantId == Plant).ExecuteDeleteAsync();
                await db.OutsourceReceipts.IgnoreQueryFilters().Where(r => r.PlantId == Plant).ExecuteDeleteAsync();
                await db.OutsourceMaterialDocs.IgnoreQueryFilters().Where(d => d.PlantId == Plant).ExecuteDeleteAsync();
                await db.OutsourcePurchaseOrderLines.IgnoreQueryFilters().Where(l => l.OutsourcePurchaseOrderId == Opo).ExecuteDeleteAsync();
                await db.OutsourcePurchaseOrders.IgnoreQueryFilters().Where(o => o.PlantId == Plant).ExecuteDeleteAsync();
                await db.WorkOrderActualCosts.IgnoreQueryFilters().Where(c => c.PlantId == Plant).ExecuteDeleteAsync();
                await db.ProductionReports.IgnoreQueryFilters().Where(r => Wos.Contains(r.WorkOrderId)).ExecuteDeleteAsync();
                await db.ProductionSessions.IgnoreQueryFilters().Where(x => Wos.Contains(x.WorkOrderId)).ExecuteDeleteAsync();
                await db.WorkOrderMaterials.IgnoreQueryFilters().Where(m => Wos.Contains(m.WorkOrderId)).ExecuteDeleteAsync();
                await db.Dispatches.IgnoreQueryFilters().Where(d => Wos.Contains(d.WorkOrderId)).ExecuteDeleteAsync();
                await db.WorkOrderOperations.IgnoreQueryFilters().Where(o => Wos.Contains(o.WorkOrderId)).ExecuteDeleteAsync();
                await db.WorkOrders.IgnoreQueryFilters().Where(w => w.PlantId == Plant).ExecuteDeleteAsync();
                await db.ProductionBatches.IgnoreQueryFilters().Where(b => b.PlantId == Plant).ExecuteDeleteAsync();
                await db.RoutingBoms.IgnoreQueryFilters().Where(b => b.RoutingId == OsRt).ExecuteDeleteAsync();
                await db.RoutingOperations.IgnoreQueryFilters().Where(o => o.RoutingId == OsRt).ExecuteDeleteAsync();
                await db.Routings.IgnoreQueryFilters().Where(r => r.RoutingId == OsRt).ExecuteDeleteAsync();
            }
            await ResetAsync((Rm, "追溯流程原料"), (Semi, "追溯流程半成品"), (Fg, "追溯流程成品"));
            using (var scope = NewScope(out var db))
            {
                // 出貨單／銷退單／後沖都沒有倉儲欄位，過帳回退到類別預設倉儲
                if (!await db.ProductCategories.IgnoreQueryFilters().AnyAsync(c => c.CategoryCode == Cat))
                    db.ProductCategories.Add(new ProductCategory
                    {
                        CategoryCode = Cat, CategoryName = "追溯流程類別", CostMethod = CostMethod.MovingAverage,
                        IsActive = true, DefaultWarehouseCode = Wh, DefaultLocationCode = Loc,
                    });
                await db.SaveChangesAsync();
                foreach (var code in new[] { Rm, Semi, Fg })
                {
                    var p = await db.Products.IgnoreQueryFilters().SingleAsync(x => x.ProductCode == code);
                    p.CategoryCode = Cat;
                    p.IqcExempt = true;   // 完整模式免驗直放正常倉（收貨、委外收回）
                }
                await db.SaveChangesAsync();

                var po = new PurchaseOrder
                {
                    PurchaseOrderId = Po, OrderDate = D, CreatedBy = UserId, SupplierCode = Supplier,
                    ApprovalStatus = DocumentApprovalStatus.Approved, PlantId = Plant, CreatedByRoleId = RoleId,
                };
                po.Lines.Add(new PurchaseOrderLine
                {
                    PurchaseOrderId = Po, LineNo = 1, ProductCode = Rm, OrderQty = 10_000m, UomCode = Uom,
                    UnitPrice = Price, TaxRate = 0.05m,
                });
                db.PurchaseOrders.Add(po);

                var so = new SalesOrder
                {
                    SalesOrderId = So, OrderDate = D, CompanyCode = Customer, CreatedBy = UserId,
                    ApprovalStatus = DocumentApprovalStatus.Approved, PlantId = Plant, CreatedByRoleId = RoleId,
                };
                so.Lines.Add(new SalesOrderLine
                {
                    SalesOrderId = So, LineNo = 1, ProductCode = Fg, OrderQty = 10_000m, UomCode = Uom,
                    StockQty = 10_000m, StockUomCode = Uom, UnitPrice = 100m, TaxRate = 0.05m,
                });
                db.SalesOrders.Add(so);

                db.Routings.Add(new Routing { RoutingId = OsRt, ProductCode = Semi, PlantId = Plant });
                db.RoutingOperations.Add(new RoutingOperation { RoutingId = OsRt, OperationSeq = 10, WorkCenterId = "FLOW-TRK-WC", TM_UNIT = 1m, UomCode = Uom });
                db.RoutingBoms.Add(new RoutingBom { RoutingId = OsRt, OperationSeq = 10, BomSeq = 1, ProductCode = Rm, Quantity = 1m, UomCode = Uom });
                await db.SaveChangesAsync();
            }
        }

        [Theory]
        [InlineData(false)]   // 簡化模式：桌機確認即過帳
        [InlineData(true)]    // 完整倉儲模式：確認後經倉儲 API（手機作業）上架／揀貨才過帳
        public async Task 收貨到銷退整條鏈_每個過帳入口都帶對追溯鍵(bool full)
        {
            _full = full;
            await SetSimplifiedAsync(full ? "false" : "true");
            try
            {
                var (gr, gr2, grt, oo, slipOs, oi, slipA, slipAr, slipB, fgLot1, gs, sr) = await BuildChainAsync();

                // ── 斷言：逐筆異動 ─────────────────────────────────────────
                using var scope = NewScope(out var db);
                var moves = await db.StockMovements.IgnoreQueryFilters().AsNoTracking()
                    .Where(m => m.PlantId == Plant)
                    .Select(m => new { m.TypeCode, m.TypeCategory, m.DocNo, m.ProductCode, m.LotNo, m.WorkOrderId, m.PartnerCode })
                    .ToListAsync();
                string Dump() => string.Join("\n", moves.Select(m => $"{m.TypeCode} {m.DocNo} {m.ProductCode} [{m.LotNo}] WO={m.WorkOrderId ?? "∅"} P={m.PartnerCode ?? "∅"}"));

                void Expect(string docNo, string typeCode, string? wo, string? partner, int count = 1)
                {
                    var hit = moves.Where(m => m.DocNo == docNo && m.TypeCode == typeCode).ToList();
                    Assert.True(hit.Count == count, $"{typeCode} {docNo} 應有 {count} 筆異動，實際 {hit.Count}\n{Dump()}");
                    Assert.All(hit, m =>
                    {
                        Assert.True(m.WorkOrderId == wo, $"{typeCode} {docNo} WorkOrderId 應為 {wo ?? "空"}，實際 {m.WorkOrderId ?? "空"}\n{Dump()}");
                        Assert.True(m.PartnerCode == partner, $"{typeCode} {docNo} PartnerCode 應為 {partner ?? "空"}，實際 {m.PartnerCode ?? "空"}\n{Dump()}");
                    });
                }

                // 交接：採購收貨／退貨＝供應商
                Expect(gr,  "PI", null, Supplier);
                Expect(gr2, "PI", null, Supplier);
                Expect(grt, "PF", null, Supplier);
                // 轉換：工單發料、退料、完工
                Expect(slipA,  "IO", WoA, null);
                Expect(slipAr, "IR", WoA, null);
                Expect(WoA,    "IT", WoA, null);
                Expect(slipB,  "IO", WoB, null);
                Expect($"{WoB}-BF", "IO", WoB, null);       // 後沖單號是「工單號-BF」，不能拿單號當工單號
                Expect(WoB,    "IT", WoB, null, count: 2);  // 分箱兩批，兩筆都要帶
                // 委外：工單＋加工廠
                Expect(oo,     "OO", WoOs, Supplier);
                Expect(slipOs, "OO", WoOs, Supplier);
                Expect(oi,     "OI", WoOs, Supplier);
                // 交接：出貨／銷退＝客戶
                Expect(gs, "GS", null, Customer);
                Expect(sr, "GR", null, Customer);

                // 沒有漏網的入口：本廠每一筆異動都在上面列過（新增了入口卻沒列，這裡會紅）
                var listed = new HashSet<string> { gr, gr2, grt, slipA, slipAr, WoA, slipB, $"{WoB}-BF", WoB, oo, slipOs, oi, gs, sr };
                Assert.True(moves.All(m => listed.Contains(m.DocNo)), $"有未列入斷言的異動：\n{Dump()}");

                // 鏈上的批號真的接得起來（第 4 步走訪用的就是這些鍵）：半成品批同時出現在 A 的產出與 B 的投入
                Assert.Contains(moves, m => m.TypeCode == "IT" && m.ProductCode == Semi && m.LotNo == SemiLot && m.WorkOrderId == WoA);
                Assert.Contains(moves, m => m.TypeCode == "IO" && m.ProductCode == Semi && m.LotNo == SemiLot && m.WorkOrderId == WoB);
                Assert.Contains(moves, m => m.TypeCode == "GS" && m.ProductCode == Fg && m.LotNo == fgLot1);
            }
            finally { await SetSimplifiedAsync(null); }
        }

        /// <summary>
        /// 整條鏈。順序有講究：委外先做，把未管控批號（空字串）的原料用完，
        /// 後沖才只扣得到 <see cref="RmLot"/>——否則後沖依儲位分配可能先扣到空批號，追溯結果就不固定。
        /// </summary>
        private async Task<(string Gr, string Gr2, string Grt, string Oo, string SlipOs, string Oi,
            string SlipA, string SlipAr, string SlipB, string FgLot1, string Gs, string Sr)> BuildChainAsync()
        {
            // ① 採購：生產用原料一批 500（RmLot）；委外用原料一張 45（未管控批號），退回 20
            var gr  = await ReceiveAsync(500m, RmLot, _full ? DeskSupLot : SupLot, _full ? SupLot : null);
            var gr2 = await ReceiveAsync(45m, "");
            var grt = await ReturnToSupplierAsync(gr2, 20m);

            // ② 委外：庫存委外發料單（INV）發 20、工單委外發料單（MaterialSlip）再發 5、收回半成品 10
            await SeedOutsourceJobAsync();
            var oo = await OutsourceIssueAsync("FLOW-TRK-OO1", 20m);
            var slipOs = await IssueSlipAsync(WoOs, MaterialSlipCategory.OutsourceIssue, Rm, 5m, "", targetSupplier: Supplier);
            var oi = await OutsourceReceiveAsync("FLOW-TRK-OI1", 10m);

            // ③ 半成品工單 A：發原料 100、退料 10、完工 50（批號 SemiLot）
            await SeedWorkOrderAsync(WoA, Semi, 50m, (Rm, 100m, MaterialIssueMethod.Push));
            var slipA  = await IssueSlipAsync(WoA, MaterialSlipCategory.InternalIssue, Rm, 100m, RmLot);
            var slipAr = await IssueSlipAsync(WoA, MaterialSlipCategory.InternalReturn, Rm, 10m, RmLot);
            await CompleteAsync(WoA, 50m, SemiLot, boxing: null);

            // ④ 成品工單 B：發半成品 50（Push）＋原料 40 後沖；分箱完工 50 → 兩箱兩批
            await SeedWorkOrderAsync(WoB, Fg, 50m, (Semi, 50m, MaterialIssueMethod.Push), (Rm, 40m, MaterialIssueMethod.Backflush));
            var slipB = await IssueSlipAsync(WoB, MaterialSlipCategory.InternalIssue, Semi, 50m, SemiLot);
            await CompleteAsync(WoB, 50m, lotNo: null, new CompletionBoxing(30m, "FLOW-TRK-BOX"));
            var fgLot1 = $"{WoB}-01";

            // ⑤ 出貨 25（第一箱）、銷退 5
            var gs = await ShipAsync(25m, fgLot1);
            var sr = await SalesReturnAsync(gs, 5m, fgLot1);
            return (gr, gr2, grt, oo, slipOs, oi, slipA, slipAr, slipB, fgLot1, gs, sr);
        }

        /// <summary>
        /// A1 第 4 步（§6.2 前兩點）：在同一條真實的鏈上，追溯服務經資料庫走得通——
        /// 從出貨的成品批反向追到原料的供應商與收貨單；從原料批正向追到客戶與出貨量（扣除銷退）。
        /// 走訪的邊界情況由 LotTraceWalkerTests 守；這裡守的是「資料庫查詢＋真實過帳寫出的鍵」接起來是對的。
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task 收貨到銷退整條鏈_追溯服務正反向都走得通(bool full)
        {
            _full = full;
            await SetSimplifiedAsync(full ? "false" : "true");
            try
            {
                var (gr, _, _, _, _, _, _, _, _, fgLot1, gs, sr) = await BuildChainAsync();
                string Lot(string prod, string lot) => TraceNodeIds.Lot(new TraceLotKey(Plant, prod, lot));
                string Wo(string wo) => TraceNodeIds.WorkOrder(new TraceWorkOrderKey(Plant, wo));

                using var scope = NewScope(out var db);
                var trace = NewTraceService(scope, db, allowed: new[] { Plant });

                // 反向：成品第一箱 → 工單 B → 半成品批＋原料批（後沖）→ 工單 A → 原料批 → 供應商、收貨單
                var back = await trace.TraceAsync(Plant, Fg, fgLot1, TraceDirection.Backward);
                string Dump(TraceGraph g) => string.Join("\n", g.Edges.Select(e => $"{e.FromId} → {e.ToId} {e.Kind} {e.Qty} [{string.Join(",", e.DocNos)}]"));
                decimal Qty(TraceGraph g, string from, string to)
                {
                    var hit = g.Edges.Where(e => e.FromId == from && e.ToId == to).ToList();
                    Assert.True(hit.Count == 1, $"應有一條 {from} → {to}\n{Dump(g)}");
                    return hit[0].Qty;
                }
                Assert.Equal(30m, Qty(back, Wo(WoB), Lot(Fg, fgLot1)));
                Assert.Equal(50m, Qty(back, Lot(Semi, SemiLot), Wo(WoB)));
                Assert.Equal(40m, Qty(back, Lot(Rm, RmLot), Wo(WoB)));          // 後沖
                Assert.Equal(50m, Qty(back, Wo(WoA), Lot(Semi, SemiLot)));
                Assert.Equal(90m, Qty(back, Lot(Rm, RmLot), Wo(WoA)));          // 發 100 退 10
                Assert.Equal(500m, Qty(back, TraceNodeIds.Supplier(Supplier), Lot(Rm, RmLot)));
                Assert.Contains(gr, back.EdgesTo(Lot(Rm, RmLot)).Single(e => e.FromId == TraceNodeIds.Supplier(Supplier)).DocNos);
                Assert.DoesNotContain(back.Nodes, n => n.Kind == TraceNodeKind.Customer);
                Assert.False(back.Truncated);
                Assert.NotEqual(DateTime.MinValue, back.TraceStartUtc);         // migration 寫入的起始時間讀得到

                // 正向：原料批 → 工單 A、B → 半成品、成品兩箱 → 客戶（出 25 退 5）
                var fwd = await trace.TraceAsync(Plant, Rm, RmLot, TraceDirection.Forward);
                Assert.Equal(90m, Qty(fwd, Lot(Rm, RmLot), Wo(WoA)));
                Assert.Equal(40m, Qty(fwd, Lot(Rm, RmLot), Wo(WoB)));
                Assert.Equal(30m, Qty(fwd, Wo(WoB), Lot(Fg, fgLot1)));
                Assert.Equal(20m, Qty(fwd, Wo(WoB), Lot(Fg, $"{WoB}-02")));    // 同工單的另一箱也在範圍內（D9）
                Assert.Equal(20m, Qty(fwd, Lot(Fg, fgLot1), TraceNodeIds.Customer(Customer)));
                var shipDocs = fwd.EdgesTo(TraceNodeIds.Customer(Customer)).Single().DocNos;
                Assert.Contains(gs, shipDocs);
                Assert.Contains(sr, shipDocs);

                // 第 6 步（§6.2 第三點）：召回報表的「在庫」與庫存表一致、「已出貨」淨額＝出 25 退 5
                var recall = await new LotTraceReportService(db, new FakeUser(Plant, RoleId), new FixedPlants(new[] { Plant }))
                    .BuildRecallAsync(fwd);
                var lotKeys = fwd.Nodes.Where(n => n.Kind == TraceNodeKind.Lot && !n.Has(TraceNodeFlags.NotLotControlled))
                    .Select(n => (n.ProductCode!, n.LotNo!)).ToHashSet();
                var invRows = (await db.Inventories.AsNoTracking().IgnorePlantFilter()
                        .Where(i => i.PlantId == Plant && i.QtyOnHand != 0).ToListAsync())
                    .Where(i => lotKeys.Contains((i.ProductCode, i.LotNo))).ToList();
                Assert.NotEmpty(invRows);
                Assert.Equal(invRows.Sum(i => i.QtyOnHand), recall.InStock.Sum(r => r.QtyOnHand));
                foreach (var g in invRows.GroupBy(i => (i.ProductCode, i.LotNo)))
                    Assert.Equal(g.Sum(i => i.QtyOnHand),
                        recall.InStock.Where(r => r.ProductCode == g.Key.ProductCode && r.LotNo == g.Key.Item2).Sum(r => r.QtyOnHand));
                Assert.Equal(20m, recall.Shipped.Where(r => r.CustomerCode == Customer).Sum(r => r.Qty));

                // 第 8 步（F5）：從「供應商＋供應商批號」出發——兩種模式都對到同一個原料批，起點以下與從批號正向追的一模一樣
                var bySup = await trace.TraceSupplierLotAsync(Plant, Supplier, SupLot);
                Assert.NotNull(bySup);
                var sg = bySup.Value;
                Assert.Equal(TraceNodeIds.Supplier(Supplier), sg.RootId);
                var startEdge = Assert.Single(sg.EdgesFrom(sg.RootId));
                Assert.Equal((Lot(Rm, RmLot), 500m, TraceEdgeKind.PartnerInflow), (startEdge.ToId, startEdge.Qty, startEdge.Kind));
                Assert.Equal(new[] { gr }, startEdge.DocNos);
                static string EdgeKey(TraceEdge e) => $"{e.FromId}|{e.ToId}|{e.Kind}|{e.Qty}|{string.Join(",", e.DocNos)}";
                Assert.Equal(fwd.Edges.Select(EdgeKey).OrderBy(x => x, StringComparer.Ordinal),
                             sg.Edges.Where(e => e.FromId != sg.RootId).Select(EdgeKey).OrderBy(x => x, StringComparer.Ordinal));
                var report = new LotTraceReportService(db, new FakeUser(Plant, RoleId), new FixedPlants(new[] { Plant }));
                var supRecall = await report.BuildRecallAsync(sg);
                Assert.Equal(recall.InStock.Sum(r => r.QtyOnHand), supRecall.InStock.Sum(r => r.QtyOnHand));
                Assert.Equal(20m, supRecall.Shipped.Where(r => r.CustomerCode == Customer).Sum(r => r.Qty));
                // 顯示：原料批帶出它的供應商批號；完整模式上架時另填的蓋過收貨明細的，收貨明細那個查不到
                Assert.Equal(new[] { SupLot }, (await report.SupplierLotsAsync(fwd))[new TraceLotKey(Plant, Rm, RmLot)]);
                if (full) Assert.Null(await trace.TraceSupplierLotAsync(Plant, Supplier, DeskSupLot));
                Assert.Null(await trace.TraceSupplierLotAsync(Plant, "FLOW-NO-SUCH-SUP", SupLot));

                // 第 9 步（§10.9）：手機追溯摘要在真 PostgreSQL 上——以 (廠, 批號) 找品號的查詢翻譯得了，
                // 反向一層（工單連同它的投入）與上面的反向圖一致，召回數字與召回報表一致
                var mobile = new MobileLotTraceController(db, new FakeUser(Plant, RoleId), new AllowMobileLotTrace(), new AllowAllPermission(), trace, report);
                static JsonElement Data(IActionResult r) => JsonDocument.Parse(JsonSerializer.Serialize(
                    Assert.IsType<OkObjectResult>(r).Value, new JsonSerializerOptions(JsonSerializerDefaults.Web))).RootElement.GetProperty("data");
                var mFg = Data(await mobile.Get(fgLot1, null, default));
                Assert.Equal(Fg, mFg.GetProperty("start").GetProperty("productCode").GetString());
                var mWo = Assert.Single(mFg.GetProperty("sources").EnumerateArray());
                Assert.Equal(("WorkOrder", WoB, 30m), (mWo.GetProperty("kind").GetString(), mWo.GetProperty("workOrderId").GetString(), mWo.GetProperty("qty").GetDecimal()));
                Assert.Equal(new[] { (Rm, RmLot, 40m), (Semi, SemiLot, 50m) }.OrderBy(x => x.Item1, StringComparer.Ordinal),
                    mWo.GetProperty("inputs").EnumerateArray().Select(i => (i.GetProperty("productCode").GetString()!, i.GetProperty("lotNo").GetString()!, i.GetProperty("qty").GetDecimal())));
                Assert.Equal(1, mFg.GetProperty("recall").GetProperty("customers").GetInt32());   // 出 25 退 5，仍有淨量
                var mRm = Data(await mobile.Get(RmLot, null, default));
                var mSup = Assert.Single(mRm.GetProperty("sources").EnumerateArray());
                Assert.Equal(("Supplier", Supplier, 500m), (mSup.GetProperty("kind").GetString(), mSup.GetProperty("partnerCode").GetString(), mSup.GetProperty("qty").GetDecimal()));
                Assert.Contains(gr, mSup.GetProperty("docNos").EnumerateArray().Select(x => x.GetString()));
                Assert.Equal(new[] { SupLot }, mRm.GetProperty("start").GetProperty("supplierLots").EnumerateArray().Select(x => x.GetString()));
                Assert.Equal(recall.InStock.Count, mRm.GetProperty("recall").GetProperty("inStockLocations").GetInt32());
                Assert.IsType<NotFoundObjectResult>(await mobile.Get("FLOW-TRK-NO-SUCH-LOT", null, default));

                // 委外收回的半成品：來源是委外工單，投入的原料沒有批號（未管控、不展開），加工廠記在工單上
                var os = await trace.TraceAsync(Plant, Semi, "FLOW-TRK-OSLOT", TraceDirection.Backward);
                Assert.Equal(10m, Qty(os, Wo(WoOs), Lot(Semi, "FLOW-TRK-OSLOT")));
                Assert.Equal(25m, Qty(os, Lot(Rm, ""), Wo(WoOs)));
                Assert.True(os.Node(Lot(Rm, "")).Has(TraceNodeFlags.NotLotControlled));
                Assert.Contains(Supplier, os.Node(Wo(WoOs)).Processors);
                Assert.DoesNotContain(os.Nodes, n => n.Kind == TraceNodeKind.Supplier);

                // 權限（D7，default-deny）：用真的廠別判定服務，查無此使用者的角色 → 沒有任何廠可展開
                var denied = await new LotTraceService(db, new FakeUser(Plant, RoleId), Svc<IPlantSwitchService>(scope), Svc<ISystemParamService>(scope))
                    .TraceAsync(Plant, Fg, fgLot1, TraceDirection.Backward);
                Assert.Equal(TraceNodeKind.OtherPlant, Assert.Single(denied.Nodes).Kind);
                Assert.NotNull(scope.ServiceProvider.GetService<ILotTraceService>());   // INVModule 有註冊
            }
            finally { await SetSimplifiedAsync(null); }
        }

        private LotTraceService NewTraceService(IServiceScope scope, ApplicationDbContext db, string[] allowed)
            => new(db, new FakeUser(Plant, RoleId), new FixedPlants(allowed), Svc<ISystemParamService>(scope));

        /// <summary>手機作業權限一律允許（權限閘門本身由 MobileLotTraceControllerTests 釘住）。</summary>
        private sealed class AllowMobileLotTrace : IMobilePermissionService
        {
            public Task<IEnumerable<MobileModule>> GetAllowedModulesAsync(string roleId) => Task.FromResult(Enumerable.Empty<MobileModule>());
            public Task<bool> CanExecuteAsync(string roleId, string moduleKey, string actionKey) => Task.FromResult(true);
            public Task<IEnumerable<string>> GetAllowedActionKeysAsync(string roleId, string moduleKey) => Task.FromResult(Enumerable.Empty<string>());
        }

        /// <summary>測試沒有登入者與角色指派：直接給定可展開的廠。</summary>
        private sealed class FixedPlants : IPlantSwitchService
        {
            private readonly string[] _ids;
            public FixedPlants(string[] ids) => _ids = ids;
            public Task<SwitchablePlants> GetSwitchablePlantsAsync(string? userId)
                => Task.FromResult(new SwitchablePlants(_ids.Select(i => new Plant { Id = i }).ToList(), RoleIsRestricted: true));
            public Task<PlantSwitchOutcome> TrySwitchAsync(string? userId, string? plantId) => throw new NotSupportedException();
        }

        // ── 主檔／工單 ───────────────────────────────────────────────────

        private async Task SeedWorkOrderAsync(string wo, string product, decimal qty,
            params (string Product, decimal Required, MaterialIssueMethod Method)[] mats)
        {
            using var scope = NewScope(out var db);
            db.ProductionBatches.Add(new ProductionBatch
            {
                BatchId = wo + "-PB", MrpRunId = "FLOW-TRK-MRP", MrpRunLineSeq = 1,
                ProductCode = product, Quantity = qty, PlantId = Plant, CreatedByRoleId = RoleId,
            });
            var w = new WorkOrder
            {
                WorkOrderId = wo, ProductionBatchId = wo + "-PB", ProductCode = product, RoutingId = "FLOW-TRK-RT0",
                Quantity = qty, Status = WorkOrderStatus.Released, ApprovalStatus = DocumentApprovalStatus.Approved,
                PlantId = Plant,
                PlannedStartDate = D.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
                PlannedEndDate   = D.AddDays(5).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
            };
            var op = new WorkOrderOperation { WorkOrderId = wo, OperationSeq = 10, OperationName = "OP10", WorkCenterId = "FLOW-TRK-WC", UnitTime = 1m };
            var seq = 1;
            foreach (var (p, required, method) in mats)
                op.Materials.Add(new WorkOrderMaterial
                {
                    WorkOrderId = wo, OperationSeq = 10, BomSeq = seq++, ProductCode = p,
                    RequiredQty = required, UomCode = Uom, UnitCost = Price, IssueMethod = method,
                });
            w.Operations.Add(op);
            db.WorkOrders.Add(w);
            await db.SaveChangesAsync();
        }

        /// <summary>工單發退料單：存成已確認揀料（狀態機由 MfgMaterialSlipFlowTests 守），再走真的「過帳」按鈕。</summary>
        private async Task<string> IssueSlipAsync(string wo, MaterialSlipCategory category, string product, decimal qty,
            string lot, string? targetSupplier = null)
        {
            var id = $"FLOW-TRK-SL-{wo[^3..]}-{(int)category}";
            var isReturn = category is MaterialSlipCategory.InternalReturn or MaterialSlipCategory.OutsourceReturn or MaterialSlipCategory.ReworkReturn;
            using (var scope = NewScope(out var db))
            {
                var mat = await db.WorkOrderMaterials.IgnoreQueryFilters().AsNoTracking()
                    .FirstOrDefaultAsync(m => m.WorkOrderId == wo && m.ProductCode == product);
                var slip = new MaterialSlip
                {
                    SlipId = id, SlipNo = id, Category = category, Status = MaterialSlipStatus.Confirmed, SlipDate = D,
                    SourceDocType = "WorkOrder", SourceDocId = wo, TargetSupplierCode = targetSupplier, PlantId = Plant,
                };
                slip.Lines.Add(new MaterialSlipLine
                {
                    SlipId = id, LineNo = 1, ProductCode = product, RequestedQty = qty, ConfirmedQty = qty, UomCode = Uom,
                    SourceLineId = mat == null ? null : $"{mat.OperationSeq}_{mat.BomSeq}",
                    FromWarehouseCode = isReturn ? null : Wh, FromLocationCode = isReturn ? null : Loc,
                    ToWarehouseCode = isReturn ? Wh : null, ToLocationCode = isReturn ? Loc : null,
                    LotNo = lot,
                });
                db.MaterialSlips.Add(slip);
                await db.SaveChangesAsync();
            }
            (await Slips.IssueAsync(id)).AssertOk($"{wo} 發退料單 {category} 過帳");
            return id;
        }

        /// <summary>完工：補上派工、報工（後沖依實際投入扣料），走真的完工入庫服務。</summary>
        private async Task CompleteAsync(string wo, decimal qty, string? lotNo, CompletionBoxing? boxing)
        {
            using (var scope = NewScope(out var db))
            {
                var w = await db.WorkOrders.IgnoreQueryFilters().SingleAsync(x => x.WorkOrderId == wo);
                w.Status = WorkOrderStatus.Completed;
                db.Dispatches.Add(new Dispatch
                {
                    DispatchId = wo + "-DP", WorkOrderId = wo, OperationSeq = 10, Quantity = qty, QtyDone = qty,
                    Status = DispatchStatus.Closed, PlantId = Plant,
                });
                db.ProductionSessions.Add(new ProductionSession
                {
                    SessionId = wo + "-S1", DispatchId = wo + "-DP", WorkOrderId = wo, Status = ProductionSessionStatus.Closed,
                    StartAt = DateTime.UtcNow.AddHours(-2), OperatorId = UserId, PlantId = Plant,
                });
                db.ProductionReports.Add(new ProductionReport
                {
                    ReportId = wo + "-R1", SessionId = wo + "-S1", DispatchId = wo + "-DP", WorkOrderId = wo,
                    QtyOk = qty, QtyNg = 0m, PlantId = Plant,
                });
                await db.SaveChangesAsync();
            }
            using (var scope = NewScope(out _))
                await Svc<IProductionCompletionService>(scope).CompleteAsync(wo, Plant, Wh, Loc, lotNo, boxing);
        }

        private async Task SeedOutsourceJobAsync()
        {
            using var scope = NewScope(out var db);
            db.ProductionBatches.Add(new ProductionBatch
            {
                BatchId = WoOs + "-PB", MrpRunId = "FLOW-TRK-MRP", MrpRunLineSeq = 2,
                ProductCode = Semi, Quantity = 10m, PlantId = Plant, CreatedByRoleId = RoleId,
            });
            db.WorkOrders.Add(new WorkOrder
            {
                WorkOrderId = WoOs, ProductionBatchId = WoOs + "-PB", ProductCode = Semi, RoutingId = OsRt,
                Quantity = 10m, Status = WorkOrderStatus.Released, ApprovalStatus = DocumentApprovalStatus.Approved,
                PlantId = Plant, IsOutsource = true, OutsourceSupplierCode = Supplier,
            });
            db.OutsourcePurchaseOrders.Add(new OutsourcePurchaseOrder
            {
                OutsourcePurchaseOrderId = Opo, SupplierCode = Supplier, OrderDate = D,
                Status = OutsourcePoStatus.Confirmed, PlantId = Plant, CreatedByRoleId = RoleId,
            });
            db.OutsourcePurchaseOrderLines.Add(new OutsourcePurchaseOrderLine
            {
                OutsourcePurchaseOrderId = Opo, LineNo = 1, SourceWorkOrderId = WoOs,
                OperationSeq = 10, ProductCode = Semi, Qty = 10m, UomCode = Uom,
            });
            await db.SaveChangesAsync();
        }

        // ── 採購收貨／退貨 ───────────────────────────────────────────────

        private async Task<string> ReceiveAsync(decimal q, string lot, string? supplierLot = null, string? putAwaySupplierLot = null)
        {
            var before = await IdsAsync(db => db.GoodsReceipts.IgnoreQueryFilters().Where(d => d.PlantId == Plant).Select(d => d.GoodsReceiptId));
            using (var scope = NewScope(out var db))
            {
                var ctrl = NewReceiptController(scope, db);
                var saved = await ctrl.Save(new GoodsReceiptFormVm
                {
                    ReceiptDate = D, CreatedBy = UserId, SupplierCode = Supplier,
                    Lines =
                    {
                        new GoodsReceiptLineVm
                        {
                            LineNo = 1, PurchaseOrderId = Po, PoLineNo = 1, ProductCode = Rm, ReceiptQty = q, StockQty = q, LotNo = lot,
                            SupplierLotNo = supplierLot,
                            UomCode = Uom, StockUomCode = Uom, UnitPrice = Price, ExchangeRate = 1m, TaxRate = 0.05m,
                            LineAmount = q * Price, TaxAmount = q * Price * 0.05m, TotalAmount = q * Price * 1.05m, AmountLocal = q * Price * 1.05m,
                        },
                    },
                });
                Assert.True(saved is ContentResult, $"收貨存檔：{ModelErrors(ctrl)}");
            }
            var id = (await IdsAsync(db => db.GoodsReceipts.IgnoreQueryFilters().Where(d => d.PlantId == Plant).Select(d => d.GoodsReceiptId))).Except(before).Single();
            using (var scope = NewScope(out var db))
                if ((await db.GoodsReceipts.IgnoreQueryFilters().AsNoTracking().SingleAsync(g => g.GoodsReceiptId == id)).Status == DocStatus.Draft)
                    AssertOk(await NewReceiptController(scope, db).Confirm(id), "收貨確認");
            if (_full) await PutAwayAsync("PI", null, id, q, lot, putAwaySupplierLot);
            return id;
        }

        private async Task<string> ReturnToSupplierAsync(string gr, decimal q)
        {
            var before = await IdsAsync(db => db.GoodsReturns.IgnoreQueryFilters().Where(d => d.PlantId == Plant).Select(d => d.GoodsReturnId));
            using (var scope = NewScope(out var db))
            {
                var ctrl = NewGoodsReturnController(scope, db);
                var saved = await ctrl.Save(new GoodsReturnFormVm
                {
                    ReturnDate = D, CreatedBy = UserId, SupplierCode = Supplier,
                    Lines =
                    {
                        new GoodsReturnLineVm
                        {
                            LineNo = 1, GoodsReceiptId = gr, ReceiptLineNo = 1, ProductCode = Rm, ReturnQty = q, StockQty = q,
                            UomCode = Uom, StockUomCode = Uom, UnitPrice = Price, ExchangeRate = 1m, TaxRate = 0.05m,
                            LineAmount = q * Price, TaxAmount = q * Price * 0.05m, TotalAmount = q * Price * 1.05m, AmountLocal = q * Price * 1.05m,
                        },
                    },
                });
                Assert.True(saved is ContentResult, $"退貨存檔：{ModelErrors(ctrl)}");
            }
            var id = (await IdsAsync(db => db.GoodsReturns.IgnoreQueryFilters().Where(d => d.PlantId == Plant).Select(d => d.GoodsReturnId))).Except(before).Single();
            using (var scope = NewScope(out var db))
                if ((await db.GoodsReturns.IgnoreQueryFilters().AsNoTracking().SingleAsync(g => g.GoodsReturnId == id)).Status == DocStatus.Draft)
                    AssertOk(await NewGoodsReturnController(scope, db).Confirm(id), "退貨確認");
            if (_full) await PickAsync("PF", id, q, "");
            return id;
        }

        // ── 委外 ─────────────────────────────────────────────────────────

        private async Task<string> OutsourceIssueAsync(string docId, decimal q)
        {
            using (var scope = NewScope(out var db))
            {
                var doc = new OutsourceMaterialDoc
                {
                    OutsourceMaterialDocId = docId, IssueDate = D, TypeCode = "OO", TypeCategory = "Outsource",
                    SupplierCode = Supplier, WorkOrderCode = WoOs, OutsourcePurchaseOrderId = Opo,
                    PlantId = Plant, CreatedByRoleId = RoleId, CreatedBy = UserId,
                    Status = DocStatus.Draft, ApprovalStatus = DocumentApprovalStatus.Approved,
                };
                doc.Lines.Add(new OutsourceMaterialDocLine
                {
                    OutsourceMaterialDocId = docId, LineNo = 1, ProductCode = Rm, Qty = q, StockQty = q,
                    UomCode = Uom, StockUomCode = Uom, WhCode = Wh, LocationCode = Loc,
                });
                db.OutsourceMaterialDocs.Add(doc);
                await db.SaveChangesAsync();
            }
            using (var scope = NewScope(out var db))
                AssertOk(await NewOutsourceMaterialController(scope, db).Confirm(docId), "委外發料確認");
            if (_full) await PickAsync("OO", docId, q, "");
            return docId;
        }

        private async Task<string> OutsourceReceiveAsync(string id, decimal q)
        {
            using (var scope = NewScope(out var db))
            {
                var rec = new OutsourceReceipt
                {
                    OutsourceReceiptId = id, OutsourcePurchaseOrderId = Opo, SupplierCode = Supplier,
                    ReceiptDate = D, CreatedBy = UserId, ExchangeRate = 1m, TypeCode = "OI", TypeCategory = "Purchase",
                    Status = DocStatus.Draft, ApprovalStatus = DocumentApprovalStatus.Approved, PlantId = Plant, CreatedByRoleId = RoleId,
                };
                rec.Lines.Add(new OutsourceReceiptLine
                {
                    OutsourceReceiptId = id, LineNo = 1, OpoLineNo = 1, ProductCode = Semi,
                    ReceiptQty = q, StockQty = q, UomCode = Uom, StockUomCode = Uom, UnitCost = 3m,
                    LineAmount = q * 3m, TotalAmount = q * 3m, AmountLocal = q * 3m, ExchangeRate = 1m,
                    WhCode = Wh, LocationCode = Loc, LotNo = "FLOW-TRK-OSLOT",
                });
                db.OutsourceReceipts.Add(rec);
                await db.SaveChangesAsync();
            }
            using (var scope = NewScope(out var db))
            {
                var json = Assert.IsType<JsonResult>(await NewOutsourceReceiptController(scope, db).Confirm(id));
                var ok = json.Value!.GetType().GetProperty("success")?.GetValue(json.Value);
                Assert.True(Equals(ok, true), $"委外收貨確認：{json.Value.GetType().GetProperty("message")?.GetValue(json.Value)}");
            }
            if (_full) await PutAwayAsync("OI", "OutsourceReceipt", id, q, "FLOW-TRK-OSLOT");
            return id;
        }

        // ── 出貨／銷退 ───────────────────────────────────────────────────

        private async Task<string> ShipAsync(decimal q, string lot)
        {
            var before = await IdsAsync(db => db.GoodsShipments.IgnoreQueryFilters().Where(d => d.PlantId == Plant).Select(d => d.GoodsShipmentId));
            using (var scope = NewScope(out var db))
            {
                var ctrl = NewShipmentController(scope, db);
                var saved = await ctrl.Save(new GoodsShipmentFormVm
                {
                    ShipDate = D, CompanyCode = Customer, SalesOrderId = So, CreatedBy = UserId,
                    Lines =
                    {
                        new GoodsShipmentLineVm
                        {
                            LineNo = 1, SalesOrderId = So, SoLineNo = 1, ProductCode = Fg, ShipQty = q,
                            UomCode = Uom, StockUomCode = Uom, UnitPrice = 100m, ExchangeRate = 1m, TaxRate = 0.05m,
                            LineAmount = q * 100m, TaxAmount = q * 5m, TotalAmount = q * 105m,
                        },
                    },
                });
                Assert.True(saved is ContentResult, $"出貨存檔：{ModelErrors(ctrl)}");
            }
            var id = (await IdsAsync(db => db.GoodsShipments.IgnoreQueryFilters().Where(d => d.PlantId == Plant).Select(d => d.GoodsShipmentId))).Except(before).Single();
            // 桌機出貨單表單沒有批號欄位（批號由倉庫揀貨時決定）；簡化模式直接過帳，這裡先把批號寫進明細
            if (!_full) await SetLineLotAsync(db => db.GoodsShipmentLines.IgnoreQueryFilters().Where(l => l.GoodsShipmentId == id), lot);
            using (var scope = NewScope(out var db))
                AssertOk(await NewShipmentController(scope, db).Confirm(id), "出貨確認");
            if (_full) await PickAsync("GS", id, q, lot);
            return id;
        }

        private async Task<string> SalesReturnAsync(string gs, decimal q, string lot)
        {
            var before = await IdsAsync(db => db.SalesReturns.IgnoreQueryFilters().Where(d => d.PlantId == Plant).Select(d => d.SalesReturnId));
            using (var scope = NewScope(out var db))
            {
                var ctrl = NewSalesReturnController(scope, db);
                var saved = await ctrl.Save(new SalesReturnFormVm
                {
                    ReturnDate = D, CompanyCode = Customer, GoodsShipmentId = gs, CreatedBy = UserId,
                    Lines =
                    {
                        new SalesReturnLineVm
                        {
                            LineNo = 1, GoodsShipmentId = gs, ShipmentLineNo = 1, ProductCode = Fg, ReturnQty = q,
                            UomCode = Uom, StockUomCode = Uom, UnitPrice = 100m, ExchangeRate = 1m, TaxRate = 0.05m,
                            LineAmount = q * 100m, TaxAmount = q * 5m, TotalAmount = q * 105m,
                        },
                    },
                });
                Assert.True(saved is ContentResult, $"銷退存檔：{ModelErrors(ctrl)}");
            }
            var id = (await IdsAsync(db => db.SalesReturns.IgnoreQueryFilters().Where(d => d.PlantId == Plant).Select(d => d.SalesReturnId))).Except(before).Single();
            if (!_full) await SetLineLotAsync(db => db.SalesReturnLines.IgnoreQueryFilters().Where(l => l.SalesReturnId == id), lot);
            using (var scope = NewScope(out var db))
                AssertOk(await NewSalesReturnController(scope, db).Confirm(id), "銷退確認");
            if (_full) await PutAwayAsync("GR", null, id, q, lot);
            return id;
        }

        private async Task SetLineLotAsync<T>(Func<ApplicationDbContext, IQueryable<T>> lines, string lot) where T : class
        {
            using var scope = NewScope(out var db);
            foreach (var l in await lines(db).ToListAsync())
                db.Entry(l).Property("LotNo").CurrentValue = lot;
            await db.SaveChangesAsync();
        }

        // ── 倉儲 API（完整模式＝手機作業那條路）──────────────────────────

        private async Task PutAwayAsync(string typeCode, string? docType, string docNo, decimal qty, string lot, string? supplierLot = null)
        {
            using var scope = NewScope(out var db);
            var r = await NewWarehouseController(scope, db).PutAway(new WarehouseApiController.PutAwayRequest
            {
                TypeCode = typeCode, DocType = docType, DocNo = docNo, LineNo = 1, WhCode = Wh, LocationCode = Loc, LotNo = lot, Qty = qty,
                SupplierLotNo = supplierLot,
            });
            Assert.True(r is OkObjectResult, $"{typeCode} {docNo} 上架：{(r as ObjectResult)?.Value}");
        }

        private async Task PickAsync(string typeCode, string docNo, decimal qty, string lot)
        {
            using var scope = NewScope(out var db);
            var r = await NewWarehouseController(scope, db).Pick(new WarehouseApiController.PickRequest
            {
                TypeCode = typeCode, DocNo = docNo, LineNo = 1,
                Picks = { new WarehouseApiController.PickItem { LocationCode = Loc, LotNo = lot, Qty = qty } },
            });
            Assert.True(r is OkObjectResult, $"{typeCode} {docNo} 揀貨：{(r as ObjectResult)?.Value}");
        }

        // ── 共用 ─────────────────────────────────────────────────────────

        private static void AssertOk(IActionResult r, string what)
            => Assert.True(r is OkObjectResult, $"{what}：{(r as ObjectResult)?.Value}");

        private static string ModelErrors(Controller c) =>
            string.Join("；", c.ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage));

        private async Task<HashSet<string>> IdsAsync(Func<ApplicationDbContext, IQueryable<string>> q)
        {
            using var scope = NewScope(out var db);
            return (await q(db).ToListAsync()).ToHashSet();
        }

        private async Task SetSimplifiedAsync(string? value)
        {
            using var scope = NewScope(out _);
            await Svc<ISystemParamService>(scope).SetAsync(ProjectZSystemParamKeys.InvSimplifiedMode, value);
        }

        private ControllerContext Ctx(TestControllerServices sp)
            => new() { HttpContext = new DefaultHttpContext { RequestServices = sp } };

        private WarehouseApiController NewWarehouseController(IServiceScope scope, ApplicationDbContext db)
        {
            var sp = new TestControllerServices(scope.ServiceProvider, db, Plant, RoleId);
            return new WarehouseApiController(
                db, sp.GetRequiredService<IUserContext>(), sp.GetRequiredService<IInventoryPostingService>(),
                sp.GetRequiredService<IInventoryService>(), sp.GetRequiredService<IPermissionService>(),
                sp.GetRequiredService<IUomService>(), sp.GetRequiredService<IStringLocalizer<ProjectZSharedResource>>(),
                sp.GetRequiredService<IAPInvoiceService>(), sp.GetRequiredService<IARInvoiceService>(),
                sp.GetRequiredService<IJournalEntryService>(), sp.GetRequiredService<IARCreditNoteService>(),
                sp.GetRequiredService<IAPDebitNoteService>(), sp.GetRequiredService<IInventoryReservationService>())
            { ControllerContext = Ctx(sp) };
        }

        private GoodsReceiptController NewReceiptController(IServiceScope scope, ApplicationDbContext db)
        {
            var sp = new TestControllerServices(scope.ServiceProvider, db, Plant, RoleId);
            return new GoodsReceiptController(
                db, sp.GetRequiredService<IPurchaseService>(), sp.GetRequiredService<IUserContext>(),
                sp.GetRequiredService<IPermissionService>(), sp.GetRequiredService<IDateTimeService>(),
                sp.GetRequiredService<IApprovalService>(), sp.GetRequiredService<IPlantParamService>(),
                sp.GetRequiredService<IInventoryPostingService>(), sp.GetRequiredService<IUomService>(),
                sp.GetRequiredService<ICurrencyService>(), sp.GetRequiredService<IAPInvoiceService>(),
                sp.GetRequiredService<IStringLocalizer<ProjectZSharedResource>>())
            { ControllerContext = Ctx(sp) };
        }

        private GoodsReturnController NewGoodsReturnController(IServiceScope scope, ApplicationDbContext db)
        {
            var sp = new TestControllerServices(scope.ServiceProvider, db, Plant, RoleId);
            return new GoodsReturnController(
                db, sp.GetRequiredService<IPurchaseService>(), sp.GetRequiredService<IUserContext>(),
                sp.GetRequiredService<IPermissionService>(), sp.GetRequiredService<IDateTimeService>(),
                sp.GetRequiredService<IApprovalService>(), sp.GetRequiredService<IPlantParamService>(),
                sp.GetRequiredService<IInventoryPostingService>(), sp.GetRequiredService<IUomService>(),
                sp.GetRequiredService<ICurrencyService>(), sp.GetRequiredService<IStringLocalizer<ProjectZSharedResource>>(),
                sp.GetRequiredService<IAPInvoiceService>(), sp.GetRequiredService<IAPDebitNoteService>())
            { ControllerContext = Ctx(sp) };
        }

        private OutsourceMaterialController NewOutsourceMaterialController(IServiceScope scope, ApplicationDbContext db)
        {
            var sp = new TestControllerServices(scope.ServiceProvider, db, Plant, RoleId);
            return new OutsourceMaterialController(
                db, sp.GetRequiredService<IUserContext>(), sp.GetRequiredService<IPermissionService>(),
                sp.GetRequiredService<IDateTimeService>(), sp.GetRequiredService<IApprovalService>(),
                sp.GetRequiredService<IPlantParamService>(), sp.GetRequiredService<IDocNumberService>(),
                sp.GetRequiredService<IInventoryPostingService>(), sp.GetRequiredService<IUomService>(),
                sp.GetRequiredService<ICurrencyService>(), sp.GetRequiredService<IStringLocalizer<ProjectZSharedResource>>())
            { ControllerContext = Ctx(sp) };
        }

        private OutsourceReceiptController NewOutsourceReceiptController(IServiceScope scope, ApplicationDbContext db)
        {
            var sp = new TestControllerServices(scope.ServiceProvider, db, Plant, RoleId);
            return new OutsourceReceiptController(
                db, sp.GetRequiredService<IUserContext>(), sp.GetRequiredService<IPermissionService>(),
                sp.GetRequiredService<IDateTimeService>(), sp.GetRequiredService<IApprovalService>(),
                sp.GetRequiredService<IDocNumberService>(), sp.GetRequiredService<IInventoryPostingService>(),
                sp.GetRequiredService<IPlantParamService>(), sp.GetRequiredService<IUomService>(),
                sp.GetRequiredService<ICurrencyService>(), sp.GetRequiredService<IAPInvoiceService>(),
                sp.GetRequiredService<IExportService>(), sp.GetRequiredService<IInventoryReservationService>(),
                sp.GetRequiredService<IOutsourceReceiptSettlementService>(), sp.GetRequiredService<IJournalEntryService>(),
                sp.GetRequiredService<IStringLocalizer<ProjectZSharedResource>>())
            { ControllerContext = Ctx(sp) };
        }

        private GoodsShipmentController NewShipmentController(IServiceScope scope, ApplicationDbContext db)
        {
            var sp = new TestControllerServices(scope.ServiceProvider, db, Plant, RoleId);
            return new GoodsShipmentController(
                db, sp.GetRequiredService<IUserContext>(), sp.GetRequiredService<IPermissionService>(),
                sp.GetRequiredService<IDateTimeService>(), sp.GetRequiredService<IApprovalService>(),
                sp.GetRequiredService<IDocNumberService>(), sp.GetRequiredService<IInventoryPostingService>(),
                sp.GetRequiredService<IInventoryService>(), sp.GetRequiredService<IUomService>(),
                sp.GetRequiredService<ICurrencyService>(), sp.GetRequiredService<IPlantParamService>(),
                sp.GetRequiredService<IARInvoiceService>(), sp.GetRequiredService<IStringLocalizer<ProjectZSharedResource>>(),
                sp.GetRequiredService<IInventoryReservationService>())
            { ControllerContext = Ctx(sp) };
        }

        private SalesReturnController NewSalesReturnController(IServiceScope scope, ApplicationDbContext db)
        {
            var sp = new TestControllerServices(scope.ServiceProvider, db, Plant, RoleId);
            return new SalesReturnController(
                db, sp.GetRequiredService<IUserContext>(), sp.GetRequiredService<IPermissionService>(),
                sp.GetRequiredService<IDateTimeService>(), sp.GetRequiredService<IApprovalService>(),
                sp.GetRequiredService<IDocNumberService>(), sp.GetRequiredService<IInventoryPostingService>(),
                sp.GetRequiredService<IUomService>(), sp.GetRequiredService<ICurrencyService>(),
                sp.GetRequiredService<IPlantParamService>(), sp.GetRequiredService<ISamplingPlanService>(),
                sp.GetRequiredService<IStringLocalizer<ProjectZSharedResource>>(),
                sp.GetRequiredService<IARInvoiceService>(), sp.GetRequiredService<IARCreditNoteService>())
            { ControllerContext = Ctx(sp) };
        }
    }
}
