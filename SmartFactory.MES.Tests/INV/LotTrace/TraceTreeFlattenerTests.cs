using SmartFactory.MES.Modules.INV.Services.LotTrace;
using Xunit;

namespace SmartFactory.MES.Tests.INV.LotTrace
{
    /// <summary>
    /// 追溯圖攤平成畫面上的樹（lot-traceability-a1.md F1／F2，第 6 步）。畫面、列印、匯出共用這一份結果，
    /// 所以「每個節點只展開一次」「方向決定子節點」在這裡釘住，三處不會各自出錯。
    /// </summary>
    public class TraceTreeFlattenerTests
    {
        private static TraceNode Lot(string product, string lot, int depth = 0, TraceNodeFlags flags = TraceNodeFlags.None) =>
            new(TraceNodeIds.Lot(new("P1", product, lot)), TraceNodeKind.Lot, depth, "P1", product, lot, null, null, flags, 0m, [], []);

        private static TraceNode Wo(string id, int depth) =>
            new(TraceNodeIds.WorkOrder(new("P1", id)), TraceNodeKind.WorkOrder, depth, "P1", null, null, id, null, TraceNodeFlags.None, 0m, [], []);

        private static TraceNode Supplier(string code, int depth) =>
            new(TraceNodeIds.Supplier(code), TraceNodeKind.Supplier, depth, null, null, null, null, code, TraceNodeFlags.None, 0m, [], []);

        private static TraceEdge E(TraceNode from, TraceNode to, TraceEdgeKind kind, decimal qty, params string[] docs) =>
            new(from.Id, to.Id, kind, qty, docs);

        private static TraceGraph G(TraceDirection dir, TraceNode root, TraceNode[] nodes, TraceEdge[] edges) =>
            new(root.Id, dir, DateTime.MinValue, 20, false, nodes, edges);

        [Fact]
        public void 只有起點_一列且沒有連入的邊()
        {
            var fg = Lot("FG", "F1");
            var row = Assert.Single(TraceTreeFlattener.Flatten(G(TraceDirection.Backward, fg, [fg], [])));
            Assert.Equal(0, row.Level);
            Assert.Null(row.Via);
            Assert.False(row.AlreadyShown);
        }

        /// <summary>反向：子節點是「流進來的來源」——成品 ← 工單 ← 原料 ← 供應商，深度逐層加一。</summary>
        [Fact]
        public void 反向_子節點是來源_層級逐層加一()
        {
            var fg = Lot("FG", "F1"); var wo = Wo("WO-1", 1); var raw = Lot("RM", "V1", 2); var sup = Supplier("S1", 3);
            var rows = TraceTreeFlattener.Flatten(G(TraceDirection.Backward, fg, [fg, wo, raw, sup],
            [
                E(wo, fg, TraceEdgeKind.WorkOrderOutput, 50m, "WO-1"),
                E(raw, wo, TraceEdgeKind.WorkOrderInput, 60m, "MI-1"),
                E(sup, raw, TraceEdgeKind.PartnerInflow, 100m, "GR-1"),
            ]));

            Assert.Equal(new[] { fg.Id, wo.Id, raw.Id, sup.Id }, rows.Select(r => r.Node.Id));
            Assert.Equal(new[] { 0, 1, 2, 3 }, rows.Select(r => r.Level));
            Assert.Equal(TraceEdgeKind.WorkOrderOutput, rows[1].Via!.Value.Kind);
            Assert.Equal(60m, rows[2].Via!.Value.Qty);
            Assert.Equal(new[] { "GR-1" }, rows[3].Via!.Value.DocNos);
        }

        /// <summary>正向：子節點是「流出去的去向」。同一張圖用反向攤平，從原料出發會找不到任何子節點。</summary>
        [Fact]
        public void 正向_子節點是去向()
        {
            var raw = Lot("RM", "V1"); var wo = Wo("WO-1", 1); var fg = Lot("FG", "F1", 2);
            var edges = new[] { E(raw, wo, TraceEdgeKind.WorkOrderInput, 60m), E(wo, fg, TraceEdgeKind.WorkOrderOutput, 50m) };

            var fwd = TraceTreeFlattener.Flatten(G(TraceDirection.Forward, raw, [raw, wo, fg], edges));
            Assert.Equal(new[] { raw.Id, wo.Id, fg.Id }, fwd.Select(r => r.Node.Id));

            var bwd = TraceTreeFlattener.Flatten(G(TraceDirection.Backward, raw, [raw, wo, fg], edges));
            Assert.Single(bwd);
        }

        /// <summary>同一批原料經兩張工單進同一個成品批（分兩次投料）：第二次出現只標「見上方」、不再展開它的來源。</summary>
        [Fact]
        public void 共用節點_第二次出現標見上方_不再展開()
        {
            var fg = Lot("FG", "F1"); var w1 = Wo("WO-1", 1); var w2 = Wo("WO-2", 1);
            var raw = Lot("RM", "V1", 2); var sup = Supplier("S1", 3);
            var rows = TraceTreeFlattener.Flatten(G(TraceDirection.Backward, fg, [fg, w1, w2, raw, sup],
            [
                E(w1, fg, TraceEdgeKind.WorkOrderOutput, 30m), E(w2, fg, TraceEdgeKind.WorkOrderOutput, 20m),
                E(raw, w1, TraceEdgeKind.WorkOrderInput, 40m), E(raw, w2, TraceEdgeKind.WorkOrderInput, 25m),
                E(sup, raw, TraceEdgeKind.PartnerInflow, 100m),
            ]));

            Assert.Equal(new[] { fg.Id, w1.Id, raw.Id, sup.Id, w2.Id, raw.Id }, rows.Select(r => r.Node.Id));
            Assert.False(rows[2].AlreadyShown);
            Assert.True(rows[5].AlreadyShown);
            Assert.Equal(25m, rows[5].Via!.Value.Qty);     // 第二次出現仍顯示它自己那條邊的量
            Assert.Single(rows, r => r.Node.Id == sup.Id); // 供應商只出現一次
        }

        /// <summary>重工繞回來（同品號不良批 → 重工工單 → 新批 → 再重工回原批）：不得無窮展開。</summary>
        [Fact]
        public void 循環_不會無窮展開()
        {
            var a = Lot("FG", "A"); var w = Wo("RW-1", 1); var b = Lot("FG", "B", 2);
            var rows = TraceTreeFlattener.Flatten(G(TraceDirection.Forward, a, [a, w, b],
            [
                E(a, w, TraceEdgeKind.WorkOrderInput, 5m), E(w, b, TraceEdgeKind.WorkOrderOutput, 5m),
                E(b, w, TraceEdgeKind.WorkOrderInput, 1m),
            ]));

            Assert.Equal(4, rows.Count);
            Assert.True(rows[3].AlreadyShown);
            Assert.Equal(w.Id, rows[3].Node.Id);
        }

        /// <summary>同一層依節點種類、再依 Id 排序：批號在工單前、工單在往來對象前，結果穩定可比對。</summary>
        [Fact]
        public void 同層排序_依節點種類再依Id()
        {
            var root = Lot("FG", "F1");
            var s = Supplier("S9", 1); var w = Wo("WO-9", 1); var l2 = Lot("FG", "Z", 1); var l1 = Lot("FG", "A", 1);
            var rows = TraceTreeFlattener.Flatten(G(TraceDirection.Backward, root, [root, s, w, l2, l1],
            [
                E(s, root, TraceEdgeKind.PartnerInflow, 1m), E(w, root, TraceEdgeKind.WorkOrderOutput, 1m),
                E(l2, root, TraceEdgeKind.LotChange, 1m), E(l1, root, TraceEdgeKind.LotChange, 1m),
            ]));

            Assert.Equal(new[] { root.Id, l1.Id, l2.Id, w.Id, s.Id }, rows.Select(r => r.Node.Id));
        }

        /// <summary>
        /// 樹狀線：同層最後一個畫「└─」、其餘「├─」；祖先那一層還有後續兄弟才畫「│」。
        /// 若一律畫「│」，已經結束的分支底下會多出豎線，看起來像還連著別的東西。
        /// </summary>
        [Fact]
        public void 樹狀線_依是否最後一個與祖先是否還有兄弟()
        {
            //  FG
            //  ├─ WO-1
            //  │  └─ RM/A
            //  │     └─ S1
            //  └─ WO-2
            //     └─ RM/B
            var fg = Lot("FG", "F1"); var w1 = Wo("WO-1", 1); var w2 = Wo("WO-2", 1);
            var a = Lot("RM", "A", 2); var b = Lot("RM", "B", 2); var s1 = Supplier("S1", 3);
            var rows = TraceTreeFlattener.Flatten(G(TraceDirection.Backward, fg, [fg, w1, w2, a, b, s1],
            [
                E(w1, fg, TraceEdgeKind.WorkOrderOutput, 1m), E(w2, fg, TraceEdgeKind.WorkOrderOutput, 1m),
                E(a, w1, TraceEdgeKind.WorkOrderInput, 1m), E(b, w2, TraceEdgeKind.WorkOrderInput, 1m),
                E(s1, a, TraceEdgeKind.PartnerInflow, 1m),
            ]));

            string G2(TraceTreeRow r) => r.Guide.Replace('\u00A0', ' ');
            Assert.Equal(new[] { "", "├─ ", "│  └─ ", "│     └─ ", "└─ ", "   └─ " }, rows.Select(G2));
            Assert.Equal(new[] { fg.Id, w1.Id, a.Id, s1.Id, w2.Id, b.Id }, rows.Select(r => r.Node.Id));
        }

        [Fact]
        public void 起點不在節點清單_回空()
        {
            var g = new TraceGraph("L|X|Y|Z", TraceDirection.Forward, DateTime.MinValue, 20, false, [], []);
            Assert.Empty(TraceTreeFlattener.Flatten(g));
        }
    }
}
