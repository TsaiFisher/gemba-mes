using SmartFactory.MES.Modules.INV.Services.LotTrace;
using Xunit;

namespace SmartFactory.MES.Tests.INV.LotTrace
{
    /// <summary>
    /// 手機追溯摘要的組裝（lot-traceability-a1.md F4 第二步、§10.9，第 9 步）：純函式，手工組圖。
    /// 走訪本身由 <see cref="LotTraceWalkerTests"/> 釘住；這裡只管「反向一層怎麼挑、召回怎麼數」。
    /// </summary>
    public class LotTraceMobileSummaryTests
    {
        private const string P1 = "P1";
        private static readonly TraceLotKey Fg = new(P1, "FG", "F1");
        private static readonly IReadOnlyList<string> NoDocs = Array.Empty<string>();

        private static TraceNode Lot(TraceLotKey k, int depth, TraceNodeFlags f = TraceNodeFlags.None, decimal before = 0m,
            IReadOnlyList<TraceUnlinkedFlow>? unlinked = null)
            => new(TraceNodeIds.Lot(k), TraceNodeKind.Lot, depth, k.PlantId, k.ProductCode, k.LotNo, null, null, f, before, unlinked ?? [], []);
        private static TraceNode Wo(string wo, int depth)
            => new(TraceNodeIds.WorkOrder(new(P1, wo)), TraceNodeKind.WorkOrder, depth, P1, "FG", null, wo, null, TraceNodeFlags.None, 0m, [], []);
        private static TraceNode Supplier(string code, int depth)
            => new(TraceNodeIds.Supplier(code), TraceNodeKind.Supplier, depth, null, null, null, null, code, TraceNodeFlags.None, 0m, [], []);
        private static TraceNode Other(int seq, string product, int depth)
            => new(TraceNodeIds.OtherPlant(seq), TraceNodeKind.OtherPlant, depth, "P9", product, "SECRET", null, "S-SECRET", TraceNodeFlags.None, 0m, [], []);

        private static TraceGraph Backward(TraceNode root, IEnumerable<TraceNode> more, IEnumerable<TraceEdge> edges)
            => new(root.Id, TraceDirection.Backward, DateTime.MinValue, LotTraceMobileSummaryBuilder.BackwardDepth, true,
                   new[] { root }.Concat(more).ToList(), edges.ToList());
        private static TraceGraph Forward(bool truncated = false)
            => new(TraceNodeIds.Lot(Fg), TraceDirection.Forward, DateTime.MinValue, 30, truncated, [Lot(Fg, 0)], []);

        [Fact]
        public void 反向一層_供應商帶單號_工單帶它的投入批_其他廠不帶廠批號單號往來對象()
        {
            var root = Lot(Fg, 0);
            var wo = Wo("WO-1", 1);
            var rmA = Lot(new(P1, "RM", "A1"), 2);
            var rmN = Lot(new(P1, "SCREW", ""), 2, TraceNodeFlags.NotLotControlled);
            var oth = Other(1, "RM2", 2);
            var sup = Supplier("S1", 1);
            var othSrc = Other(2, "FG", 1);
            var upstream = Lot(new(P1, "RM", "A0"), 3);   // 不該出現：只列工單的直接投入
            var g = Backward(root, [wo, rmA, rmN, oth, sup, othSrc, upstream],
            [
                new(wo.Id, root.Id, TraceEdgeKind.WorkOrderOutput, 60m, ["WO-1"]),
                new(rmA.Id, wo.Id, TraceEdgeKind.WorkOrderInput, 120m, ["MS-1"]),
                new(rmN.Id, wo.Id, TraceEdgeKind.WorkOrderInput, 300m, ["MS-1"]),
                new(oth.Id, wo.Id, TraceEdgeKind.WorkOrderInput, 7m, ["MS-2"]),
                new(upstream.Id, rmA.Id, TraceEdgeKind.LotChange, 120m, ["WP-1"]),
                new(sup.Id, root.Id, TraceEdgeKind.PartnerInflow, 5m, ["GR-1", "GR-2"]),
                new(othSrc.Id, root.Id, TraceEdgeKind.CrossPlant, 3m, ["XI-1"]),
            ]);

            var s = LotTraceMobileSummaryBuilder.Build(Fg, g, Forward(), RecallScope.Empty);

            Assert.Equal(new[] { "OtherPlant", "Supplier", "WorkOrder" }, s.Sources.Select(x => x.Kind));
            var o = s.Sources[0];
            Assert.Equal(("CrossPlant", (string?)null, (string?)null, (string?)null, "FG", 3m), (o.Relation, o.PlantId, o.LotNo, o.PartnerCode, o.ProductCode, o.Qty));
            Assert.Empty(o.DocNos);
            var sp = s.Sources[1];
            Assert.Equal(("PartnerInflow", "S1", 5m), (sp.Relation, sp.PartnerCode, sp.Qty));
            Assert.Equal(new[] { "GR-1", "GR-2" }, sp.DocNos);
            Assert.Empty(sp.Inputs);
            var w = s.Sources[2];
            Assert.Equal(("WorkOrderOutput", "WO-1", 60m), (w.Relation, w.WorkOrderId, w.Qty));
            Assert.Equal(new[] { ("Lot", "RM", (string?)"A1", 120m, false), ("OtherPlant", "RM2", null, 7m, false), ("Lot", "SCREW", "", 300m, true) },
                         w.Inputs.Select(i => (i.Kind, i.ProductCode, i.LotNo, i.Qty, i.NotLotControlled)));
        }

        [Fact]
        public void 起點的來源不明量與起始前量_由根節點帶出()
        {
            var root = Lot(Fg, 0, TraceNodeFlags.BeforeTraceStart, before: 12m,
                unlinked: [new TraceUnlinkedFlow("AJ", 4m, ["AJ-1"]), new TraceUnlinkedFlow("BI", 1.5m, ["BI-1"])]);
            var s = LotTraceMobileSummaryBuilder.Build(Fg, Backward(root, [], []), Forward(), RecallScope.Empty);
            Assert.Empty(s.Sources);
            Assert.Equal((5.5m, 12m), (s.UnlinkedInQty, s.BeforeTraceStartQty));
        }

        [Fact]
        public void 召回數字_客戶只算扣銷退後仍有淨量的_出貨單不算銷退單_在庫批數去重()
        {
            var recall = new RecallScope(
                Shipped:
                [
                    new RecallShippedRow(P1, "C1", "GS-1", false, "SO-1", null, "FG", "F1", 10m),
                    new RecallShippedRow(P1, "C1", "GS-2", false, "SO-1", null, "FG", "F2", 5m),
                    new RecallShippedRow(P1, "C2", "GS-3", false, "SO-2", null, "FG", "F1", 4m),
                    new RecallShippedRow(P1, "C2", "SR-1", true,  "SO-2", null, "FG", "F1", -4m),   // C2 全退：不算
                    new RecallShippedRow(P1, "C1", "GS-1", false, "SO-1", null, "FG", "F2", 1m),    // 同一張出貨單另一批
                ],
                InStock:
                [
                    new RecallInStockRow(P1, "FG01", "A1", "FG", "F1", [], 3m),
                    new RecallInStockRow(P1, "FG01", "A2", "FG", "F1", [], 2m),
                    new RecallInStockRow(P1, "FG01", "A2", "FG", "F2", [], 2m),
                ],
                InProcess: [new RecallInProcessRow(P1, "WO-9", "FG", null, 1m, 0m, [])],
                Departed: [new RecallDepartedRow(RecallDepartedKind.Scrap, P1, "FG", "F1", null, null, 1m, ["SC-1"]),
                           new RecallDepartedRow(RecallDepartedKind.ReturnedToSupplier, P1, "RM", "A1", "S1", null, 2m, ["PR-1"])],
                Other: [new RecallOtherRow(RecallOtherKind.Truncated, P1, "FG", "F9", null, 1m, NoDocs)]);

            var s = LotTraceMobileSummaryBuilder.Build(Fg, Backward(Lot(Fg, 0), [], []), Forward(truncated: true), recall);

            Assert.Equal(new LotTraceMobileRecall(Customers: 1, ShipmentDocs: 3, InStockLocations: 3, InStockLots: 2,
                InProcessWorkOrders: 1, Departed: 2, Other: 1), s.Recall);
            Assert.True(s.ForwardTruncated);
        }

        [Fact]
        public void 截斷提示只看正向_反向只取兩層本來就會截斷()
        {
            // 反向深度 2 幾乎必定截斷（測試輔助一律給 true）；那不代表召回範圍不完整，不能提示。
            var s = LotTraceMobileSummaryBuilder.Build(Fg, Backward(Lot(Fg, 0), [], []), Forward(truncated: false), RecallScope.Empty);
            Assert.False(s.ForwardTruncated);
        }

        [Fact]
        public void 方向給反_丟例外()
        {
            var back = Backward(Lot(Fg, 0), [], []);
            Assert.Throws<ArgumentException>(() => LotTraceMobileSummaryBuilder.Build(Fg, Forward(), Forward(), RecallScope.Empty));
            Assert.Throws<ArgumentException>(() => LotTraceMobileSummaryBuilder.Build(Fg, back, back, RecallScope.Empty));
        }
    }
}
