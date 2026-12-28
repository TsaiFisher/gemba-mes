using Moq;
using SmartFactory.MES.Data;
using SmartFactory.MES.Models;
using SmartFactory.MES.Modules.BAS.Models;
using SmartFactory.MES.Modules.INV.Models;
using SmartFactory.MES.Modules.INV.Services.LotTrace;
using SmartFactory.MES.Modules.MFG.Models;
using SmartFactory.MES.Modules.ORD.Models;
using SmartFactory.MES.Services;
using Xunit;

namespace SmartFactory.MES.Tests.INV.LotTrace
{
    /// <summary>
    /// 召回範圍報表（lot-traceability-a1.md F3，第 6 步）與箱號換批號（F1）。
    ///
    /// <para>追溯圖用正式的走訪＋<see cref="EfTraceMovementSource"/> 從 InMemory 的 StockMovement 走出來，
    /// 不手捏圖：召回範圍拆單據時重讀異動，兩邊判斷若不一致（例如起始時間、往來對象的歸類），
    /// 「已出貨列加總＝圖上的邊」這條就會紅。</para>
    ///
    /// <para>情境（P1 有權限、P2 沒有）：原料 RM/V1 收自 S1 →（WO-A 一般工單，已結案）成品 FG/F1 ＋副產品 BP（未管控批號）；
    /// V1 另投 WO-B（生產中）與重工 WO-C（已結案、沒有產出）；V1 退 3 給 S2、調整出 1；起始前已有 7。
    /// F1 出貨 GS-1／GS-2 給 C1、銷退 SR-1、報廢 2、跨廠撥 1 給 P2（已撥入）、另撥 1 未撥入。</para>
    /// </summary>
    public class LotTraceReportServiceTests : TestBase
    {
        private const string P1 = "P1", P2 = "P2";
        private static readonly DateTime Start = new(2026, 12, 18, 7, 0, 0, DateTimeKind.Utc);
        private static readonly DateTime After = Start.AddDays(1), Before = Start.AddDays(-1);
        private static readonly TraceLotKey V1 = new(P1, "RM", "V1");
        private static readonly TraceLotKey F1 = new(P1, "FG", "F1");

        private readonly LotTraceReportService _svc;

        public LotTraceReportServiceTests()
        {
            var user = new Mock<IUserContext>();
            user.SetupGet(u => u.UserId).Returns("U1");
            var plants = new Mock<IPlantSwitchService>();
            plants.Setup(p => p.GetSwitchablePlantsAsync("U1"))
                  .ReturnsAsync(new SwitchablePlants(new[] { new Plant { Id = P1, Name = "P1" } }, RoleIsRestricted: true));
            _svc = new LotTraceReportService(_context, user.Object, plants.Object);
        }

        private int _seq;
        private void Move(string doc, string type, string? cat, int dir, decimal qty, TraceLotKey lot,
            string? wo = null, string? partner = null, DateTime? at = null, int line = 1)
        {
            _context.StockMovements.Add(new StockMovement
            {
                DocNo = doc, DocLineNo = line, TypeCode = type, TypeCategory = cat, Direction = dir,
                PlantId = lot.PlantId, ProductCode = lot.ProductCode, LotNo = lot.LotNo, LocationCode = "LOC",
                StockQty = qty, Qty = qty, StockUomCode = "PCS", UomCode = "PCS", UnitCost = 1m, TotalCost = qty,
                MovementDate = new DateOnly(2026, 12, 19), WorkOrderId = wo, PartnerCode = partner,
                CreatedAt = (at ?? After).AddSeconds(++_seq),
            });
        }

        private void SeedScenario()
        {
            Move("GR-0", "PI", "Purchase", +1, 7m, V1, partner: "S1", at: Before);     // 起始前
            Move("GR-1", "PI", "Purchase", +1, 100m, V1, partner: "S1");
            Move("MI-A", "MI", "Production", -1, 60m, V1, wo: "WO-A");
            Move("IT-A", "IT", "Production", +1, 50m, F1, wo: "WO-A");
            Move("IT-A", "IT", "Production", +1, 3m, new(P1, "BP", ""), wo: "WO-A", line: 2);
            Move("MI-B", "MI", "Production", -1, 20m, V1, wo: "WO-B");
            Move("MI-C", "MI", "Rework", -1, 5m, V1, wo: "WO-C");
            Move("GRT-1", "PR", "Purchase", -1, 3m, V1, partner: "S2");
            Move("AJ-1", "AJ", "Adjust", -1, 1m, V1);
            Move("GS-1", "GS", "Sales", -1, 30m, F1, partner: "C1");
            Move("GS-2", "GS", "Sales", -1, 10m, F1, partner: "C1");
            Move("SR-1", "SR", "Sales", +1, 5m, F1, partner: "C1");
            Move("SC-1", "SC", "Scrap", -1, 2m, F1);
            Move("XP-1", "XP", "Transfer", -1, 1m, F1);
            Move("XP-1", "XI", "Transfer", +1, 1m, new(P2, "FG", "F1"));
            Move("XP-2", "XP", "Transfer", -1, 1m, F1);

            _context.GoodsShipments.AddRange(
                new GoodsShipment { GoodsShipmentId = "GS-1", PlantId = P1, CompanyCode = "C1", CreatedBy = "u", SalesOrderId = "SO-1", ShipDate = new DateOnly(2026, 12, 19) },
                new GoodsShipment { GoodsShipmentId = "GS-2", PlantId = P1, CompanyCode = "C1", CreatedBy = "u", SalesOrderId = "SO-2", ShipDate = new DateOnly(2026, 12, 20) });
            _context.SalesReturns.Add(new SalesReturn { SalesReturnId = "SR-1", PlantId = P1, CompanyCode = "C1", CreatedBy = "u", GoodsShipmentId = "GS-1", ReturnDate = new DateOnly(2026, 12, 21) });

            _context.WorkOrders.AddRange(
                new WorkOrder { WorkOrderId = "WO-A", PlantId = P1, ProductCode = "FG", Status = WorkOrderStatus.Closed },
                new WorkOrder { WorkOrderId = "WO-B", PlantId = P1, ProductCode = "FG", Status = WorkOrderStatus.InProgress },
                new WorkOrder { WorkOrderId = "WO-C", PlantId = P1, ProductCode = "RM", Status = WorkOrderStatus.Closed, Type = WorkOrderType.Rework });

            _context.Warehouses.AddRange(
                new Warehouse { WhCode = "WH1", WhName = "W1", PlantId = P1 },
                new Warehouse { WhCode = "WH2", WhName = "W2", PlantId = P1 });
            _context.StorageLocations.AddRange(
                new StorageLocation { WhCode = "WH1", LocationCode = "LOC1", LocationName = "L1" },
                new StorageLocation { WhCode = "WH2", LocationCode = "LOC2", LocationName = "L2" });
            // 現存量刻意不等於異動加總：報表要讀 Inventory，不是自己推算（F3）
            _context.Inventories.AddRange(
                new Inventory { PlantId = P1, ProductCode = "RM", LotNo = "V1", LocationCode = "LOC1", QtyOnHand = 11m },
                new Inventory { PlantId = P1, ProductCode = "FG", LotNo = "F1", LocationCode = "LOC2", QtyOnHand = 9m },
                new Inventory { PlantId = P1, ProductCode = "FG", LotNo = "F1", LocationCode = "LOC1", QtyOnHand = 0m },
                new Inventory { PlantId = P2, ProductCode = "FG", LotNo = "F1", LocationCode = "LOC1", QtyOnHand = 1m },
                new Inventory { PlantId = P1, ProductCode = "FG", LotNo = "F9", LocationCode = "LOC2", QtyOnHand = 99m });
            _context.ContainerUnits.AddRange(
                new ContainerUnit { ContainerUnitId = "BOX2", ContainerCode = "CT", PlantId = P1, ProductCode = "FG", LotNo = "F1" },
                new ContainerUnit { ContainerUnitId = "BOX1", ContainerCode = "CT", PlantId = P1, ProductCode = "FG", LotNo = "F1" },
                new ContainerUnit { ContainerUnitId = "BOX3", ContainerCode = "CT", PlantId = P1, ProductCode = "FG", LotNo = "F1", IsActive = false });
            _context.SaveChanges();
        }

        private async Task<(TraceGraph, RecallScope)> RecallFromV1()
        {
            SeedScenario();
            var g = await LotTraceWalker.WalkAsync(V1, TraceDirection.Forward, Start, new HashSet<string> { P1 }, new EfTraceMovementSource(_context));
            return (g, await _svc.BuildRecallAsync(g));
        }

        // ── 已出貨 ─────────────────────────────────────────────────

        [Fact]
        public async Task 已出貨_逐張單據_銷退為負數並帶出原出貨單的訂單()
        {
            var (_, rc) = await RecallFromV1();

            Assert.Equal(new[] { ("GS-1", false, "SO-1", 30m), ("GS-2", false, "SO-2", 10m), ("SR-1", true, "SO-1", -5m) },
                rc.Shipped.Select(s => (s.DocNo, s.IsReturn, s.SalesOrderId!, s.Qty)));
            Assert.All(rc.Shipped, s => Assert.Equal(("C1", "FG", "F1", P1), (s.CustomerCode, s.ProductCode, s.LotNo, s.PlantId)));
            Assert.Equal(new DateOnly(2026, 12, 21), rc.Shipped.Single(s => s.IsReturn).DocDate);
        }

        /// <summary>拆單據重讀異動，必須和走訪同一套判斷：同一客戶同一批的列加總＝圖上那條邊的淨量（扣除銷退）。</summary>
        [Fact]
        public async Task 已出貨_列加總等於追溯圖上的邊()
        {
            var (g, rc) = await RecallFromV1();
            var edge = Assert.Single(g.Edges, e => e.ToId == TraceNodeIds.Customer("C1"));
            Assert.Equal(edge.Qty, rc.Shipped.Sum(s => s.Qty));
            Assert.Equal(35m, edge.Qty);
        }

        /// <summary>起始前的出貨不在圖上，也不得出現在單據列（否則列加總會大於邊）。</summary>
        [Fact]
        public async Task 已出貨_起始前的出貨不列()
        {
            Move("GS-0", "GS", "Sales", -1, 4m, F1, partner: "C1", at: Before);
            var (g, rc) = await RecallFromV1();
            Assert.DoesNotContain(rc.Shipped, s => s.DocNo == "GS-0");
            Assert.Equal(g.Edges.Single(e => e.ToId == TraceNodeIds.Customer("C1")).Qty, rc.Shipped.Sum(s => s.Qty));
        }

        // ── 仍在庫 ─────────────────────────────────────────────────

        [Fact]
        public async Task 仍在庫_讀Inventory_帶倉庫與箱號_排除零庫存與圖外的批()
        {
            var (_, rc) = await RecallFromV1();

            Assert.Equal(new[] { ("FG", "F1", "WH2", "LOC2", 9m), ("RM", "V1", "WH1", "LOC1", 11m) },
                rc.InStock.Select(s => (s.ProductCode, s.LotNo, s.WhCode!, s.LocationCode, s.QtyOnHand)));
            Assert.Equal(new[] { "BOX1", "BOX2" }, rc.InStock.Single(s => s.LotNo == "F1").ContainerIds);   // 停用的 BOX3 不列
            Assert.Empty(rc.InStock.Single(s => s.LotNo == "V1").ContainerIds);
            Assert.DoesNotContain(rc.InStock, s => s.PlantId == P2);    // 無權限的廠：只在另列顯示品號與數量
        }

        /// <summary>未管控批號（批號空字串）不查庫存：那會把同品號所有來源的庫存都算進召回範圍（D6）。</summary>
        [Fact]
        public async Task 仍在庫_未管控批號不查()
        {
            _context.Inventories.Add(new Inventory { PlantId = P1, ProductCode = "BP", LotNo = "", LocationCode = "LOC1", QtyOnHand = 50m });
            var (_, rc) = await RecallFromV1();
            Assert.DoesNotContain(rc.InStock, s => s.ProductCode == "BP");
        }

        // ── 工單 ───────────────────────────────────────────────────

        [Fact]
        public async Task 仍在製_未結案工單_列淨投入與已產出()
        {
            var (_, rc) = await RecallFromV1();
            var row = Assert.Single(rc.InProcess);
            Assert.Equal(("WO-B", WorkOrderStatus.InProgress, 20m, 0m), (row.WorkOrderId, row.Status!.Value, row.NetInput, row.OutputSoFar));
        }

        [Theory]
        [InlineData(WorkOrderStatus.Planned, true)]
        [InlineData(WorkOrderStatus.Released, true)]
        [InlineData(WorkOrderStatus.InProgress, true)]
        [InlineData(WorkOrderStatus.Completed, true)]   // 完工待入庫：量還在現場
        [InlineData(WorkOrderStatus.Closed, false)]
        [InlineData(WorkOrderStatus.Void, false)]
        public void 仍在製的判定(WorkOrderStatus status, bool expected) =>
            Assert.Equal(expected, LotTraceReportService.IsStillInProcess(status));

        /// <summary>查不到工單（例如資料權限看不到）：仍列為在製，寧寬勿漏。</summary>
        [Fact]
        public void 查不到工單_視為仍在製() => Assert.True(LotTraceReportService.IsStillInProcess(null));

        [Fact]
        public async Task 已結案有產出的工單_不列_量由產出批的去向表達()
        {
            var (_, rc) = await RecallFromV1();
            Assert.DoesNotContain(rc.InProcess, r => r.WorkOrderId == "WO-A");
            Assert.DoesNotContain(rc.Departed, r => r.WorkOrderId == "WO-A");
        }

        // ── 已離開 ─────────────────────────────────────────────────

        [Fact]
        public async Task 已離開_報廢_退回供應商_重工損失()
        {
            var (_, rc) = await RecallFromV1();

            var scrap = Assert.Single(rc.Departed, d => d.Kind == RecallDepartedKind.Scrap);
            Assert.Equal(("FG", "F1", 2m), (scrap.ProductCode, scrap.LotNo, scrap.Qty));
            Assert.Equal(new[] { "SC-1" }, scrap.DocNos);

            var ret = Assert.Single(rc.Departed, d => d.Kind == RecallDepartedKind.ReturnedToSupplier);
            Assert.Equal(("S2", "V1", 3m), (ret.PartnerCode!, ret.LotNo, ret.Qty));

            var loss = Assert.Single(rc.Departed, d => d.Kind == RecallDepartedKind.ReworkLoss);
            Assert.Equal(("WO-C", 5m), (loss.WorkOrderId!, loss.Qty));
            Assert.Equal(new[] { "MI-C" }, loss.DocNos);
        }

        [Fact]
        public async Task 一般工單結案無產出_不是重工損失()
        {
            SeedScenario();
            var c = _context.WorkOrders.IgnorePlantFilter().Single(w => w.WorkOrderId == "WO-C");
            c.Type = WorkOrderType.Normal;
            _context.SaveChanges();
            var g = await LotTraceWalker.WalkAsync(V1, TraceDirection.Forward, Start, new HashSet<string> { P1 }, new EfTraceMovementSource(_context));
            var rc = await _svc.BuildRecallAsync(g);
            Assert.Equal(RecallDepartedKind.ClosedWithoutOutput, rc.Departed.Single(d => d.WorkOrderId == "WO-C").Kind);
        }

        // ── 另列 ───────────────────────────────────────────────────

        [Fact]
        public async Task 另列_未管控_起始前_其他廠_在途_未連結()
        {
            var (_, rc) = await RecallFromV1();

            Assert.Equal(3m, rc.Other.Single(o => o.Kind == RecallOtherKind.NotLotControlled).Qty);
            Assert.Equal("BP", rc.Other.Single(o => o.Kind == RecallOtherKind.NotLotControlled).ProductCode);

            var pre = rc.Other.Single(o => o.Kind == RecallOtherKind.BeforeTraceStart);
            Assert.Equal(("V1", 7m), (pre.LotNo, pre.Qty));

            // D7：無權限的廠不帶廠別與批號
            var other = rc.Other.Single(o => o.Kind == RecallOtherKind.OtherPlant);
            Assert.Equal(("FG", 1m), (other.ProductCode, other.Qty));
            Assert.Null(other.PlantId);
            Assert.Null(other.LotNo);

            var transit = rc.Other.Single(o => o.Kind == RecallOtherKind.InTransit);
            Assert.Equal(("F1", 1m), (transit.LotNo, transit.Qty));
            Assert.Equal(new[] { "XP-2" }, transit.DocNos);

            var unlinked = rc.Other.Single(o => o.Kind == RecallOtherKind.Unlinked);
            Assert.Equal(("V1", "AJ", 1m), (unlinked.LotNo, unlinked.TypeCode!, unlinked.Qty));
        }

        [Fact]
        public async Task 深度截斷_列入另列()
        {
            SeedScenario();
            var g = await LotTraceWalker.WalkAsync(V1, TraceDirection.Forward, Start, new HashSet<string> { P1 }, new EfTraceMovementSource(_context), maxDepth: 1);
            Assert.True(g.Truncated);
            var rc = await _svc.BuildRecallAsync(g);
            Assert.Contains(rc.Other, o => o.Kind == RecallOtherKind.Truncated);
        }

        [Fact]
        public async Task 反向追溯圖不能產生召回範圍()
        {
            SeedScenario();
            var g = await LotTraceWalker.WalkAsync(F1, TraceDirection.Backward, Start, new HashSet<string> { P1 }, new EfTraceMovementSource(_context));
            await Assert.ThrowsAsync<ArgumentException>(() => _svc.BuildRecallAsync(g));
        }

        // ── 箱號換批號 ─────────────────────────────────────────────

        [Fact]
        public async Task 箱號_目前綁定的批號()
        {
            _context.ContainerUnits.Add(new ContainerUnit { ContainerUnitId = "BOX1", ContainerCode = "CT", PlantId = P1, ProductCode = "FG", LotNo = "F1" });
            _context.SaveChanges();
            Assert.Equal(F1, await _svc.ResolveContainerAsync(" box1 "));    // 去空白、轉大寫（箱號標籤一律大寫）
        }

        /// <summary>出貨後箱子清空：召回時手上只剩箱子的標籤，取最後一次綁定的批號。</summary>
        [Fact]
        public async Task 箱號_已清空_取最後一次綁定的批號()
        {
            _context.ContainerUnits.Add(new ContainerUnit { ContainerUnitId = "BOX1", ContainerCode = "CT", PlantId = P1 });
            _context.ContainerUnitHistories.AddRange(
                new ContainerUnitHistory { ContainerUnitId = "BOX1", PlantId = P1, Action = ContainerUnitActions.Bind, ProductCode = "FG", LotNo = "OLD", OccurredAt = After },
                new ContainerUnitHistory { ContainerUnitId = "BOX1", PlantId = P1, Action = ContainerUnitActions.Bind, ProductCode = "FG", LotNo = "F1", OccurredAt = After.AddHours(1) },
                new ContainerUnitHistory { ContainerUnitId = "BOX1", PlantId = P1, Action = ContainerUnitActions.Clear, OccurredAt = After.AddHours(2) });
            _context.SaveChanges();
            Assert.Equal(F1, await _svc.ResolveContainerAsync("BOX1"));
        }

        [Fact]
        public async Task 箱號_查不到或從未裝過_回null()
        {
            _context.ContainerUnits.Add(new ContainerUnit { ContainerUnitId = "BOX1", ContainerCode = "CT", PlantId = P1 });
            _context.SaveChanges();
            Assert.Null(await _svc.ResolveContainerAsync("BOX1"));
            Assert.Null(await _svc.ResolveContainerAsync("NOPE"));
            Assert.Null(await _svc.ResolveContainerAsync("  "));
        }

        /// <summary>D7：別廠的箱子不換算——換了等於告訴使用者那一廠的批號。</summary>
        [Fact]
        public async Task 箱號_在無權限的廠_回null()
        {
            _context.ContainerUnits.Add(new ContainerUnit { ContainerUnitId = "BOX9", ContainerCode = "CT", PlantId = P2, ProductCode = "FG", LotNo = "F1" });
            _context.SaveChanges();
            Assert.Null(await _svc.ResolveContainerAsync("BOX9"));
        }

        /// <summary>
        /// D7：箱子現在在有權限的廠、已清空，但最後一次裝的是別廠的批（箱子跨廠回收再用）——同樣不換算，
        /// 否則清空的箱子就成了查別廠批號的後門。
        /// </summary>
        [Fact]
        public async Task 箱號_已清空_最後裝的是無權限廠的批_回null()
        {
            _context.ContainerUnits.Add(new ContainerUnit { ContainerUnitId = "BOX8", ContainerCode = "CT", PlantId = P1 });
            _context.ContainerUnitHistories.Add(
                new ContainerUnitHistory { ContainerUnitId = "BOX8", PlantId = P2, Action = ContainerUnitActions.Bind, ProductCode = "FG", LotNo = "F1", OccurredAt = After });
            _context.SaveChanges();
            Assert.Null(await _svc.ResolveContainerAsync("BOX8"));
        }
    }
}
