using SmartFactory.MES.Modules.INV.Services.LotTrace;
using Xunit;

namespace SmartFactory.MES.Tests.INV.LotTrace;

/// <summary>
/// 批號追溯走訪（lot-traceability-a1.md §6.1、D4、D6–D9）。走訪是純函式：輸入異動清單、輸出追溯圖，
/// 所以邊界情況全部在這裡用手造的異動釘住，不靠資料庫。
/// </summary>
public class LotTraceWalkerTests
{
    private static readonly DateTime Start = new(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly IReadOnlySet<string> OnlyP1 = new HashSet<string> { "P1" };
    private static readonly IReadOnlySet<string> P1P2 = new HashSet<string> { "P1", "P2" };
    private int _seq;

    /// <summary>造一筆異動；時間依序遞增、預設在追溯起始時間之後。</summary>
    private TraceMovement M(string type, string? cat, int dir, string doc, string prod, string lot, decimal qty,
        string? wo = null, string? partner = null, string plant = "P1", int line = 1, DateTime? at = null)
        => new(plant, type, cat, dir, doc, line, prod, lot, qty, wo, partner, at ?? Start.AddMinutes(++_seq));

    private static string L(string prod, string lot, string plant = "P1") => TraceNodeIds.Lot(new TraceLotKey(plant, prod, lot));
    private static string W(string wo, string plant = "P1") => TraceNodeIds.WorkOrder(new TraceWorkOrderKey(plant, wo));

    private static async Task<(TraceGraph G, InMemoryTraceMovementSource Src)> Walk(
        TraceDirection dir, string prod, string lot, IEnumerable<TraceMovement> moves,
        string plant = "P1", IReadOnlySet<string>? allowed = null, int maxDepth = LotTraceRules.DefaultMaxDepth)
    {
        var src = new InMemoryTraceMovementSource(moves);
        var g = await LotTraceWalker.WalkAsync(new TraceLotKey(plant, prod, lot), dir, Start, allowed ?? OnlyP1, src, maxDepth);
        return (g, src);
    }

    private static TraceEdge Edge(TraceGraph g, string from, string to)
    {
        var hit = g.Edges.Where(e => e.FromId == from && e.ToId == to).ToList();
        Assert.True(hit.Count == 1, $"應有一條 {from} → {to}，實際 {hit.Count}。全部邊：\n{string.Join("\n", g.Edges.Select(e => $"{e.FromId} → {e.ToId} {e.Kind} {e.Qty}"))}");
        return hit[0];
    }

    private static void NoEdge(TraceGraph g, string from, string to)
        => Assert.DoesNotContain(g.Edges, e => e.FromId == from && e.ToId == to);

    /// <summary>
    /// 原料 R1（供應商收 500、退 20）→ 工單 A（發 100、退 10）→ 半成品 S1 50
    /// → 工單 B（發 S1 50＋後沖 R1 40）→ 成品 F1 30、F2 20（分箱兩批）→ F1 出貨 25、銷退 5。
    /// </summary>
    private List<TraceMovement> Chain() => new()
    {
        M("PI", "Purchase",   1, "GR1",    "RM",   "R1", 500m, partner: "SUP"),
        M("PF", "Purchase",  -1, "RT1",    "RM",   "R1",  20m, partner: "SUP"),
        M("IO", "Production",-1, "SL1",    "RM",   "R1", 100m, wo: "WOA"),
        M("IR", "Production", 1, "SL2",    "RM",   "R1",  10m, wo: "WOA"),
        M("IT", "Production", 1, "WOA",    "SEMI", "S1",  50m, wo: "WOA"),
        M("IO", "Production",-1, "SL3",    "SEMI", "S1",  50m, wo: "WOB"),
        M("IO", "Production",-1, "WOB-BF", "RM",   "R1",  40m, wo: "WOB"),
        M("IT", "Production", 1, "WOB",    "FG",   "F1",  30m, wo: "WOB", line: 1),
        M("IT", "Production", 1, "WOB",    "FG",   "F2",  20m, wo: "WOB", line: 2),
        M("GS", "Sales",     -1, "GS1",    "FG",   "F1",  25m, partner: "CUS"),
        M("GR", "Sales",      1, "SR1",    "FG",   "F1",   5m, partner: "CUS"),
    };

    // ── 多階 ─────────────────────────────────────────────────────────

    [Fact]
    public async Task 反向_多階_從成品批追到原料的供應商與收貨單()
    {
        var (g, _) = await Walk(TraceDirection.Backward, "FG", "F1", Chain());

        Assert.Equal(TraceEdgeKind.WorkOrderOutput, Edge(g, W("WOB"), L("FG", "F1")).Kind);
        Assert.Equal(30m, Edge(g, W("WOB"), L("FG", "F1")).Qty);
        Assert.Equal(50m, Edge(g, L("SEMI", "S1"), W("WOB")).Qty);
        Assert.Equal(40m, Edge(g, L("RM", "R1"), W("WOB")).Qty);
        Assert.Equal(50m, Edge(g, W("WOA"), L("SEMI", "S1")).Qty);
        Assert.Equal(90m, Edge(g, L("RM", "R1"), W("WOA")).Qty);              // 發 100 退 10
        var sup = Edge(g, TraceNodeIds.Supplier("SUP"), L("RM", "R1"));
        Assert.Equal(TraceEdgeKind.PartnerInflow, sup.Kind);
        Assert.Equal(480m, sup.Qty);                                         // 收 500 退 20
        Assert.Equal(new[] { "GR1", "RT1" }, sup.DocNos);

        // 反向不會走到同工單的另一批產出，也不會把客戶當成來源
        Assert.Null(g.FindNode(L("FG", "F2")));
        Assert.Null(g.FindNode(TraceNodeIds.Customer("CUS")));
        Assert.False(g.Truncated);
        Assert.Equal(L("FG", "F1"), g.RootId);
    }

    [Fact]
    public async Task 正向_多階_從原料批追到客戶_出貨扣除銷退()
    {
        var (g, _) = await Walk(TraceDirection.Forward, "RM", "R1", Chain());

        Assert.Equal(90m, Edge(g, L("RM", "R1"), W("WOA")).Qty);
        Assert.Equal(40m, Edge(g, L("RM", "R1"), W("WOB")).Qty);
        Assert.Equal(50m, Edge(g, W("WOA"), L("SEMI", "S1")).Qty);
        Assert.Equal(30m, Edge(g, W("WOB"), L("FG", "F1")).Qty);
        Assert.Equal(20m, Edge(g, W("WOB"), L("FG", "F2")).Qty);
        var cus = Edge(g, L("FG", "F1"), TraceNodeIds.Customer("CUS"));
        Assert.Equal(TraceEdgeKind.PartnerOutflow, cus.Kind);
        Assert.Equal(20m, cus.Qty);                                          // 出 25 退 5
        Assert.Equal(new[] { "GS1", "SR1" }, cus.DocNos);
        Assert.Equal(TraceNodeKind.Customer, g.Node(TraceNodeIds.Customer("CUS")).Kind);

        // 收貨是來源不是去向：正向不連供應商
        Assert.Null(g.FindNode(TraceNodeIds.Supplier("SUP")));
    }

    [Fact]
    public async Task 正向_退回供應商是供應商終點()
    {
        var moves = new List<TraceMovement>
        {
            M("PI", "Purchase", 1, "GR1", "RM", "R1", 100m, partner: "SUP"),
            M("PF", "Purchase",-1, "RT1", "RM", "R1", 100m, partner: "SUP2"),   // 退給另一家（換貨給代理商等）
        };
        var (g, _) = await Walk(TraceDirection.Forward, "RM", "R1", moves);
        var e = Edge(g, L("RM", "R1"), TraceNodeIds.Supplier("SUP2"));
        Assert.Equal(100m, e.Qty);
        Assert.Equal(TraceNodeKind.Supplier, g.Node(TraceNodeIds.Supplier("SUP2")).Kind);
    }

    // ── 淨量（D9）────────────────────────────────────────────────────

    [Fact]
    public async Task 全數退料_淨投入為零_不連到工單()
    {
        var moves = new List<TraceMovement>
        {
            M("IO", "Production",-1, "SL1", "RM", "R1", 10m, wo: "WOA"),
            M("IR", "Production", 1, "SL2", "RM", "R1", 10m, wo: "WOA"),
            M("IT", "Production", 1, "WOA", "FG", "F1", 5m, wo: "WOA"),
        };
        var (fwd, _) = await Walk(TraceDirection.Forward, "RM", "R1", moves);
        Assert.Null(fwd.FindNode(W("WOA")));
        var (back, _) = await Walk(TraceDirection.Backward, "FG", "F1", moves);
        NoEdge(back, L("RM", "R1"), W("WOA"));
        Assert.Null(back.FindNode(L("RM", "R1")));
    }

    [Fact]
    public async Task 作廢沖回後淨量歸零_完工與出貨都不連()
    {
        var moves = new List<TraceMovement>
        {
            M("IO", "Production",-1, "SL1", "RM", "R1", 10m, wo: "WOA"),
            M("IT", "Production", 1, "WOA", "FG", "F1", 5m, wo: "WOA"),
            M("IT", "Production",-1, "WOA", "FG", "F1", 5m, wo: "WOA"),        // 完工入庫作廢沖回（同單別、反方向、帶回原鍵）
            M("GS", "Sales",     -1, "GS1", "FG", "F9", 3m, partner: "CUS"),
            M("GS", "Sales",      1, "GS1", "FG", "F9", 3m, partner: "CUS"),   // 出貨作廢沖回
        };
        var (fwd, _) = await Walk(TraceDirection.Forward, "RM", "R1", moves);
        Assert.Empty(fwd.EdgesFrom(W("WOA")));
        Assert.True(fwd.Node(W("WOA")).Has(TraceNodeFlags.NoOutputYet));     // 作廢後等於還沒產出

        var (ship, _) = await Walk(TraceDirection.Forward, "FG", "F9", moves);
        Assert.Empty(ship.Edges);
    }

    [Fact]
    public async Task 分箱多批_同一工單的每一批都連到所有投入()
    {
        var moves = new List<TraceMovement>
        {
            M("IO", "Production",-1, "SL1", "RM", "R1", 60m, wo: "WOB"),
            M("IO", "Production",-1, "SL2", "RM", "R2", 40m, wo: "WOB"),
            M("IT", "Production", 1, "WOB", "FG", "B-01", 30m, wo: "WOB", line: 1),
            M("IT", "Production", 1, "WOB", "FG", "B-02", 30m, wo: "WOB", line: 2),
            M("IT", "Production", 1, "WOB", "FG", "B-03", 10m, wo: "WOB", line: 3),
        };
        // 正向：任一原料批 → 三箱全部（不做比例分配，寧寬勿漏）
        var (fwd, _) = await Walk(TraceDirection.Forward, "RM", "R2", moves);
        foreach (var box in new[] { "B-01", "B-02", "B-03" })
            Edge(fwd, W("WOB"), L("FG", box));
        // 反向：任一箱 → 兩批原料
        var (back, _) = await Walk(TraceDirection.Backward, "FG", "B-03", moves);
        Assert.Equal(60m, Edge(back, L("RM", "R1"), W("WOB")).Qty);
        Assert.Equal(40m, Edge(back, L("RM", "R2"), W("WOB")).Qty);
    }

    // ── 報廢（§10.3 第 1 點）──────────────────────────────────────────

    [Fact]
    public async Task 報廢帶了工單號_不是工單的投入_正向是終點()
    {
        var moves = new List<TraceMovement>
        {
            M("IO", "Production",-1, "SL1", "RM", "R1", 10m, wo: "WOA"),
            M("IT", "Production", 1, "WOA", "FG", "F1", 10m, wo: "WOA"),
            M("IJ", "Scrap",     -1, "SC1", "FG", "F1", 2m, wo: "WOA"),         // NCR 製程檢驗報廢：帶工單號
            M("IJ", "Scrap",     -1, "SC2", "FG", "OLD", 3m, wo: "WOA"),        // 另一批（不是這張工單產出的）也被報廢
        };
        // 反向從工單產出：投入只有原料，報廢的批不能被當成「投入工單的料」
        var (back, _) = await Walk(TraceDirection.Backward, "FG", "F1", moves);
        Edge(back, L("RM", "R1"), W("WOA"));
        Assert.Null(back.FindNode(L("FG", "OLD")));
        Assert.Equal(10m, Edge(back, W("WOA"), L("FG", "F1")).Qty);          // 產出量不被報廢扣掉

        var (fwd, _) = await Walk(TraceDirection.Forward, "FG", "F1", moves);
        var scrap = Edge(fwd, L("FG", "F1"), TraceNodeIds.Scrap("P1"));
        Assert.Equal(TraceEdgeKind.Scrap, scrap.Kind);
        Assert.Equal(2m, scrap.Qty);
        Assert.Null(fwd.FindNode(W("WOA")));                                // 報廢不是「投入工單」
    }

    // ── 委外 ─────────────────────────────────────────────────────────

    [Fact]
    public async Task 委外_加工廠記在工單節點_不當成收貨來源()
    {
        var moves = new List<TraceMovement>
        {
            M("PI", "Purchase", 1, "GR1", "RM",   "R1", 50m, partner: "SUP"),
            M("OO", "Outsource",-1, "OO1", "RM",   "R1", 20m, wo: "WOS", partner: "VND"),
            M("OI", "Purchase", 1, "OI1", "SEMI", "S9", 10m, wo: "WOS", partner: "VND"),
        };
        var (back, _) = await Walk(TraceDirection.Backward, "SEMI", "S9", moves);
        Assert.Equal(10m, Edge(back, W("WOS"), L("SEMI", "S9")).Qty);
        Assert.Equal(20m, Edge(back, L("RM", "R1"), W("WOS")).Qty);
        Edge(back, TraceNodeIds.Supplier("SUP"), L("RM", "R1"));
        Assert.Null(back.FindNode(TraceNodeIds.Supplier("VND")));            // 加工廠不是這批的「供應商來源」
        Assert.Equal(new[] { "VND" }, back.Node(W("WOS")).Processors);
    }

    // ── 換批號與跨廠（D4）────────────────────────────────────────────

    [Fact]
    public async Task 同廠換批號_舊批到新批_兩個方向都接得上()
    {
        var moves = new List<TraceMovement>
        {
            M("PI", "Purchase", 1, "GR1", "RM", "OLD", 30m, partner: "SUP"),
            M("WP", "Transfer",-1, "TR1", "RM", "OLD", 30m),
            M("WI", "Transfer", 1, "TR1", "RM", "NEW", 30m),
            M("GS", "Sales",   -1, "GS1", "RM", "NEW", 12m, partner: "CUS"),
        };
        var (back, _) = await Walk(TraceDirection.Backward, "RM", "NEW", moves);
        var e = Edge(back, L("RM", "OLD"), L("RM", "NEW"));
        Assert.Equal(TraceEdgeKind.LotChange, e.Kind);
        Assert.Equal(30m, e.Qty);
        Edge(back, TraceNodeIds.Supplier("SUP"), L("RM", "OLD"));

        var (fwd, _) = await Walk(TraceDirection.Forward, "RM", "OLD", moves);
        Edge(fwd, L("RM", "OLD"), L("RM", "NEW"));
        Assert.Equal(12m, Edge(fwd, L("RM", "NEW"), TraceNodeIds.Customer("CUS")).Qty);
    }

    [Fact]
    public async Task 同廠同批_只是換儲位_不產生邊()
    {
        var moves = new List<TraceMovement>
        {
            M("WP", "Transfer",-1, "TR1", "RM", "A", 5m),
            M("WI", "Transfer", 1, "TR1", "RM", "A", 5m),
        };
        var (g, _) = await Walk(TraceDirection.Forward, "RM", "A", moves);
        Assert.Empty(g.Edges);
        Assert.Empty(g.Node(L("RM", "A")).UnlinkedFlows);
    }

    [Fact]
    public async Task 換批號作廢後_不連()
    {
        var moves = new List<TraceMovement>
        {
            M("WP", "Transfer",-1, "TR1", "RM", "OLD", 30m),
            M("WI", "Transfer", 1, "TR1", "RM", "NEW", 30m),
            M("WP", "Transfer", 1, "TR1", "RM", "OLD", 30m),   // 作廢沖回
            M("WI", "Transfer",-1, "TR1", "RM", "NEW", 30m),
        };
        var (g, _) = await Walk(TraceDirection.Forward, "RM", "OLD", moves);
        Assert.Empty(g.Edges);
    }

    private List<TraceMovement> CrossPlant(bool received) => new List<TraceMovement>
    {
        M("PI", "Purchase", 1, "GR1", "RM", "R1", 40m, partner: "SUP"),
        M("XP", "Transfer",-1, "XT1", "RM", "R1", 40m, plant: "P1"),
    }.Concat(received ? new[]
    {
        M("XI", "Transfer", 1, "XT1", "RM", "R1", 40m, plant: "P2"),
        M("GS", "Sales",   -1, "GS9", "RM", "R1", 15m, partner: "CUS-B", plant: "P2"),
    } : Array.Empty<TraceMovement>()).ToList();

    [Fact]
    public async Task 跨廠_有權限_接到乙廠同一批並繼續展開()
    {
        var (fwd, _) = await Walk(TraceDirection.Forward, "RM", "R1", CrossPlant(received: true), allowed: P1P2);
        var e = Edge(fwd, L("RM", "R1", "P1"), L("RM", "R1", "P2"));
        Assert.Equal(TraceEdgeKind.CrossPlant, e.Kind);
        Assert.Equal(15m, Edge(fwd, L("RM", "R1", "P2"), TraceNodeIds.Customer("CUS-B")).Qty);

        var (back, _) = await Walk(TraceDirection.Backward, "RM", "R1", CrossPlant(received: true), plant: "P2", allowed: P1P2);
        Edge(back, L("RM", "R1", "P1"), L("RM", "R1", "P2"));
        Edge(back, TraceNodeIds.Supplier("SUP"), L("RM", "R1", "P1"));
    }

    [Fact]
    public async Task 跨廠_無權限_只留邊界節點_不帶廠批號單號往來對象_也不查該廠()
    {
        var (g, src) = await Walk(TraceDirection.Forward, "RM", "R1", CrossPlant(received: true), allowed: OnlyP1);

        var boundary = Assert.Single(g.Nodes, n => n.Kind == TraceNodeKind.OtherPlant);
        Assert.Null(boundary.PlantId);
        Assert.Null(boundary.LotNo);
        Assert.Null(boundary.PartnerCode);
        Assert.Equal("RM", boundary.ProductCode);
        Assert.DoesNotContain("P2", boundary.Id);                             // Id 會進畫面，不能藏廠別代碼
        Assert.Equal(40m, Edge(g, L("RM", "R1"), boundary.Id).Qty);
        Assert.Null(g.FindNode(TraceNodeIds.Customer("CUS-B")));             // 乙廠的客戶不能露出來
        Assert.DoesNotContain(g.Nodes, n => n.PlantId == "P2");
        Assert.Equal(new[] { "Lots:1", "TransferDocs:1" }, src.Calls);       // 沒有去查乙廠那一批的異動
    }

    [Fact]
    public async Task 跨廠_撥出未撥入_正向是在途()
    {
        var (g, _) = await Walk(TraceDirection.Forward, "RM", "R1", CrossPlant(received: false), allowed: P1P2);
        var e = Edge(g, L("RM", "R1"), TraceNodeIds.InTransit("P1", "XT1"));
        Assert.Equal(TraceEdgeKind.InTransit, e.Kind);
        Assert.Equal(40m, e.Qty);
    }

    [Fact]
    public async Task 調撥以單號加行號配對_行號不同就不是同一筆()
    {
        // D4 的配對規則：若日後撥出撥入行號不同，這支要紅（屆時要改 LotTraceRules.IsTransferCounterpart）
        var moves = new List<TraceMovement>
        {
            M("XP", "Transfer",-1, "XT1", "RM", "R1", 40m, plant: "P1", line: 1),
            M("XI", "Transfer", 1, "XT1", "RM", "R1", 40m, plant: "P2", line: 2),
            M("WP", "Transfer",-1, "TR1", "RM", "R1", 5m, line: 1),
            M("WI", "Transfer", 1, "TR1", "RM", "R2", 5m, line: 3),
        };
        var (g, _) = await Walk(TraceDirection.Forward, "RM", "R1", moves, allowed: P1P2);
        Assert.Null(g.FindNode(L("RM", "R1", "P2")));
        Assert.Null(g.FindNode(L("RM", "R2")));
        Edge(g, L("RM", "R1"), TraceNodeIds.InTransit("P1", "XT1"));
        var unlinked = Assert.Single(g.Node(L("RM", "R1")).UnlinkedFlows);  // 找不到另一邊的同廠撥出：註記，不丟掉
        Assert.Equal("WP", unlinked.TypeCode);
        Assert.Equal(-5m, unlinked.NetQty);

        Assert.True(LotTraceRules.IsTransferCounterpart(moves[0], moves[1] with { DocLineNo = 1 }));
        Assert.False(LotTraceRules.IsTransferCounterpart(moves[0], moves[1]));
        Assert.False(LotTraceRules.IsTransferCounterpart(moves[2], moves[3] with { PlantId = "P2", DocLineNo = 1 }));  // 同廠撥入必須同廠
    }

    // ── 循環、未管控批號、截斷、起始時間（D5、D6、D8）──────────────

    [Fact]
    public async Task 重工造成循環_走訪會停_每個節點只出現一次()
    {
        // 不良批 X 經重工工單 R1 變成新批 Y；Y 又經重工工單 R2 回到批 X（同品號同批號重新入庫）
        var moves = new List<TraceMovement>
        {
            M("RI", "Rework",    -1, "RS1", "FG", "X", 10m, wo: "R1"),
            M("IT", "Production", 1, "R1",  "FG", "Y", 10m, wo: "R1"),
            M("RI", "Rework",    -1, "RS2", "FG", "Y", 10m, wo: "R2"),
            M("IT", "Production", 1, "R2",  "FG", "X", 10m, wo: "R2"),
        };
        foreach (var dir in new[] { TraceDirection.Forward, TraceDirection.Backward })
        {
            var (g, _) = await Walk(dir, "FG", "X", moves);
            Assert.Equal(4, g.Nodes.Count);                                   // X、Y、R1、R2
            Assert.Equal(g.Nodes.Count, g.Nodes.Select(n => n.Id).Distinct().Count());
            Assert.False(g.Truncated);
        }
    }

    [Fact]
    public async Task 換批號來回_只經過批的循環也會停_同一批不重查()
    {
        // 批 A 換成 B、B 又換回 A：中間沒有工單，只有批的已走訪集合擋得住
        var moves = new List<TraceMovement>
        {
            M("WP", "Transfer",-1, "TR1", "RM", "A", 8m),
            M("WI", "Transfer", 1, "TR1", "RM", "B", 8m),
            M("WP", "Transfer",-1, "TR2", "RM", "B", 8m),
            M("WI", "Transfer", 1, "TR2", "RM", "A", 8m),
        };
        foreach (var dir in new[] { TraceDirection.Forward, TraceDirection.Backward })
        {
            var (g, src) = await Walk(dir, "RM", "A", moves);
            Assert.False(g.Truncated);
            Assert.Equal(2, g.Nodes.Count);                                   // A、B
            Assert.Equal(2, src.Calls.Count(c => c.StartsWith("Lots:")));     // A、B 各查一次
        }

        // 兩條路徑到同一批（反向：原料 R1 經工單 B 後沖、又經工單 A → 半成品）：只查一次
        var (chain, chainSrc) = await Walk(TraceDirection.Backward, "FG", "F1", Chain());
        Assert.Equal(3, chainSrc.Calls.Where(c => c.StartsWith("Lots:")).Sum(c => int.Parse(c["Lots:".Length..])));   // F1、S1、R1
        Assert.False(chain.Truncated);
    }

    [Fact]
    public async Task 未管控批號_標示而且不再展開()
    {
        var moves = new List<TraceMovement>
        {
            M("PI", "Purchase", 1, "GR1", "RM", "", 500m, partner: "SUP"),
            M("IO", "Production",-1, "SL1", "RM", "", 40m, wo: "WOA"),
            M("IO", "Production",-1, "SL9", "RM", "", 60m, wo: "WOZ"),       // 同品號被其他工單用掉：不能被連進來
            M("IT", "Production", 1, "WOA", "FG", "F1", 10m, wo: "WOA"),
        };
        var (g, src) = await Walk(TraceDirection.Backward, "FG", "F1", moves);
        var rm = g.Node(L("RM", ""));
        Assert.True(rm.Has(TraceNodeFlags.NotLotControlled));
        Assert.Equal(40m, Edge(g, L("RM", ""), W("WOA")).Qty);
        Assert.Null(g.FindNode(TraceNodeIds.Supplier("SUP")));
        Assert.Null(g.FindNode(W("WOZ")));
        Assert.Equal(new[] { "Lots:1", "WorkOrders:1" }, src.Calls);          // 未管控批號沒有再去查異動

        var (root, rootSrc) = await Walk(TraceDirection.Forward, "RM", "", moves);   // 起點就是未管控批號
        Assert.True(root.Node(L("RM", "")).Has(TraceNodeFlags.NotLotControlled));
        Assert.Empty(root.Edges);
        Assert.Empty(rootSrc.Calls);
    }

    [Fact]
    public async Task 深度上限_標示已截斷_不靜默停止()
    {
        // 五階：R → W1 → A → W2 → B → W3 → C → W4 → D → W5 → E
        var moves = new List<TraceMovement>();
        var lots = new[] { "R", "A", "B", "C", "D", "E" };
        for (var i = 0; i < 5; i++)
        {
            moves.Add(M("IO", "Production",-1, $"SL{i}", "P", lots[i], 1m, wo: $"W{i + 1}"));
            moves.Add(M("IT", "Production", 1, $"W{i + 1}", "P", lots[i + 1], 1m, wo: $"W{i + 1}"));
        }
        var (g, _) = await Walk(TraceDirection.Forward, "P", "R", moves, maxDepth: 3);
        Assert.True(g.Truncated);
        Assert.Equal(3, g.MaxDepth);
        Assert.True(g.Node(W("W2")).Has(TraceNodeFlags.Truncated));          // 深度 3 的節點沒有展開
        Assert.Null(g.FindNode(L("P", "B")));
        Assert.False(g.Node(L("P", "A")).Has(TraceNodeFlags.Truncated));

        var (full, _) = await Walk(TraceDirection.Forward, "P", "R", moves);
        Assert.False(full.Truncated);
        Assert.NotNull(full.FindNode(L("P", "E")));
    }

    /// <summary>
    /// 預設深度要走得完 10 階 BOM（lot-traceability-a1.md §10.7，2026-12-21 裁決 20 → 30）。
    /// 深度是「批與工單各算一層」：供應商 → 原料批 → 10 張工單 → 成品批，再經一次換批號的調撥才出貨，
    /// 兩端各要 21 層以上。預設 20 時兩個方向都會截斷，走不到供應商與客戶。
    /// </summary>
    [Fact]
    public async Task 預設深度_走得完十階BOM加一次換批號調撥()
    {
        var moves = new List<TraceMovement> { M("PI", "Purchase", 1, "GR1", "P0", "L0", 100m, partner: "SUP") };
        for (var i = 1; i <= 10; i++)
        {
            moves.Add(M("IO", "Production",-1, $"SL{i}", $"P{i - 1}", $"L{i - 1}", 1m, wo: $"W{i}"));
            moves.Add(M("IT", "Production", 1, $"W{i}", $"P{i}", $"L{i}", 1m, wo: $"W{i}"));
        }
        moves.Add(M("WP", "Transfer",-1, "TR1", "P10", "L10", 1m));
        moves.Add(M("WI", "Transfer", 1, "TR1", "P10", "L10B", 1m));
        moves.Add(M("GS", "Sales",   -1, "GS1", "P10", "L10B", 1m, partner: "CUS"));

        Assert.Equal(30, LotTraceRules.DefaultMaxDepth);
        var (fwd, _) = await Walk(TraceDirection.Forward, "P0", "L0", moves);
        Assert.False(fwd.Truncated);
        Assert.NotNull(fwd.FindNode(TraceNodeIds.Customer("CUS")));
        var (back, _) = await Walk(TraceDirection.Backward, "P10", "L10B", moves);
        Assert.False(back.Truncated);
        Assert.NotNull(back.FindNode(TraceNodeIds.Supplier("SUP")));

        // 舊預設 20：兩個方向都截斷（這正是調高的原因）
        Assert.True((await Walk(TraceDirection.Forward, "P0", "L0", moves, maxDepth: 20)).G.Truncated);
        Assert.True((await Walk(TraceDirection.Backward, "P10", "L10B", moves, maxDepth: 20)).G.Truncated);
    }

    [Fact]
    public async Task 深度上限超出範圍_拒絕()
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Walk(TraceDirection.Forward, "P", "R", Chain(), maxDepth: 0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Walk(TraceDirection.Forward, "P", "R", Chain(), maxDepth: LotTraceRules.MaxAllowedDepth + 1));
    }

    [Fact]
    public async Task 起始時間以前的異動_只註記_不成為來源也不算未接上的進出()
    {
        var moves = new List<TraceMovement>
        {
            M("IC", "Count",    1, "OPEN", "RM", "R1", 70m, at: Start.AddDays(-30)),    // 起始前的期初（沒有鍵）
            M("PI", "Purchase", 1, "OLD",  "RM", "R1", 30m, at: Start.AddDays(-10)),    // 起始前的收貨（沒有鍵）
            M("PI", "Purchase", 1, "GR1",  "RM", "R1", 50m, partner: "SUP"),
            M("IO", "Production",-1, "SL1", "RM", "R1", 20m, wo: "WOA"),
            M("IT", "Production", 1, "WOA", "FG", "F1", 5m, wo: "WOA"),
        };
        var (g, _) = await Walk(TraceDirection.Backward, "RM", "R1", moves);
        var rm = g.Node(L("RM", "R1"));
        Assert.True(rm.Has(TraceNodeFlags.BeforeTraceStart));
        Assert.Equal(100m, rm.BeforeTraceStartNetQty);
        Assert.Empty(rm.UnlinkedFlows);
        Assert.Equal(50m, Edge(g, TraceNodeIds.Supplier("SUP"), L("RM", "R1")).Qty);
        Assert.Equal(Start, g.TraceStartUtc);
    }

    [Fact]
    public async Task 接不上任何關係的進出_依單別註記淨量()
    {
        var moves = new List<TraceMovement>
        {
            M("PI", "Purchase", 1, "GR1", "RM", "R1", 50m, partner: "SUP"),
            M("IA", "Adjust",   1, "AJ1", "RM", "R1", 4m),
            M("IA", "Adjust",  -1, "AJ2", "RM", "R1", 1m),
            M("IL", "Loan",    -1, "LN1", "RM", "R1", 6m),
        };
        var (back, _) = await Walk(TraceDirection.Backward, "RM", "R1", moves);
        var inflow = Assert.Single(back.Node(L("RM", "R1")).UnlinkedFlows);
        Assert.Equal(("IA", 3m), (inflow.TypeCode, inflow.NetQty));
        Assert.Equal(new[] { "AJ1", "AJ2" }, inflow.DocNos);

        var (fwd, _) = await Walk(TraceDirection.Forward, "RM", "R1", moves);
        var outflow = Assert.Single(fwd.Node(L("RM", "R1")).UnlinkedFlows);
        Assert.Equal(("IL", -6m), (outflow.TypeCode, outflow.NetQty));
    }

    // ── 權限與查詢次數（D7、D8）──────────────────────────────────────

    [Fact]
    public async Task 起點在無權限的廠_只回邊界節點_不查任何異動()
    {
        var (g, src) = await Walk(TraceDirection.Backward, "FG", "F1", Chain(), plant: "P1", allowed: new HashSet<string> { "P2" });
        var only = Assert.Single(g.Nodes);
        Assert.Equal(TraceNodeKind.OtherPlant, only.Kind);
        Assert.Equal(only.Id, g.RootId);
        Assert.Empty(g.Edges);
        Assert.Empty(src.Calls);
    }

    [Fact]
    public async Task 每一層一次批次查詢_不逐節點查()
    {
        var (_, src) = await Walk(TraceDirection.Forward, "RM", "R1", Chain());
        // 第 0 層：R1；第 1 層：WOA、WOB（一次）；第 2 層：S1、F1、F2（一次）；第 3 層：WOB 已訪問 → 只剩客戶是終點
        Assert.Equal(new[] { "Lots:1", "WorkOrders:2", "Lots:3" }, src.Calls);
    }

    [Theory]
    [InlineData("2026-12-18T07:30:00Z", "2026-12-18T07:30:00")]
    [InlineData("2026-12-18T15:30:00+08:00", "2026-12-18T07:30:00")]   // 帶時區也換成 UTC
    [InlineData("2026-12-18T07:30:00", "2026-12-18T07:30:00")]         // 沒寫時區視為 UTC
    public void 追溯起始時間解析成UTC(string raw, string expectedUtc)
    {
        var t = LotTraceService.ParseTraceStart(raw);
        Assert.Equal(DateTimeKind.Utc, t.Kind);
        Assert.Equal(DateTime.Parse(expectedUtc, System.Globalization.CultureInfo.InvariantCulture), DateTime.SpecifyKind(t, DateTimeKind.Unspecified));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("不是時間")]
    public void 追溯起始時間缺漏或無法解析_回最小值_全部納入(string? raw)
        => Assert.Equal(DateTime.MinValue, LotTraceService.ParseTraceStart(raw));

    // ── 供應商批號起點（F5，第 8 步）：供應商為根、多個我方批合併 ──────────

    private static SupplierLotStart S(string prod, string lot, decimal qty, string doc, string plant = "P1")
        => new(new TraceLotKey(plant, prod, lot), qty, [doc]);

    private static Task<TraceGraph> WalkSup(IEnumerable<SupplierLotStart> starts, IEnumerable<TraceMovement> moves,
        IReadOnlySet<string>? allowed = null, int maxDepth = LotTraceRules.DefaultMaxDepth, InMemoryTraceMovementSource? src = null)
        => LotTraceWalker.WalkFromSupplierAsync("SUP", starts.ToList(), Start, allowed ?? OnlyP1, src ?? new InMemoryTraceMovementSource(moves), maxDepth);

    [Fact]
    public async Task 供應商批號_兩個我方批合併成一棵樹_共用的工單只出現一次()
    {
        var moves = new List<TraceMovement>
        {
            M("PI", "Purchase",   1, "GR1", "RM", "R1", 60m, partner: "SUP"),
            M("PI", "Purchase",   1, "GR2", "RM", "R2", 40m, partner: "SUP"),
            M("PF", "Purchase",  -1, "RT1", "RM", "R2",  5m, partner: "SUP"),      // 退一些回供應商：淨收 35，不會變成回頭的邊
            M("IO", "Production",-1, "SL1", "RM", "R1", 60m, wo: "WOA"),
            M("IO", "Production",-1, "SL2", "RM", "R2", 30m, wo: "WOA"),
            M("IT", "Production", 1, "WOA", "FG", "F1", 90m, wo: "WOA"),
            M("GS", "Sales",     -1, "GS1", "FG", "F1", 70m, partner: "CUS"),
        };

        var g = await WalkSup([S("RM", "R1", 60m, "GR1"), S("RM", "R2", 40m, "GR2")], moves);

        Assert.Equal(TraceNodeIds.Supplier("SUP"), g.RootId);
        Assert.Equal(TraceDirection.Forward, g.Direction);
        var root = g.Node(g.RootId);
        Assert.Equal((TraceNodeKind.Supplier, 0, "SUP"), (root.Kind, root.Depth, root.PartnerCode));
        // 根到起點批的邊：數量與單號用換算結果（對到該供應商批號的收貨量），不是整批的淨收
        Assert.Equal((TraceEdgeKind.PartnerInflow, 60m), (Edge(g, g.RootId, L("RM", "R1")).Kind, Edge(g, g.RootId, L("RM", "R1")).Qty));
        Assert.Equal(new[] { "GR2" }, Edge(g, g.RootId, L("RM", "R2")).DocNos);
        Assert.Equal(1, g.Node(L("RM", "R2")).Depth);
        Assert.Equal(60m, Edge(g, L("RM", "R1"), W("WOA")).Qty);
        Assert.Equal(30m, Edge(g, L("RM", "R2"), W("WOA")).Qty);
        Assert.Single(g.Nodes, n => n.Kind == TraceNodeKind.WorkOrder);
        Assert.Equal(70m, Edge(g, L("FG", "F1"), TraceNodeIds.Customer("CUS")).Qty);
        Assert.DoesNotContain(g.Edges, e => e.ToId == g.RootId);
        Assert.False(g.Truncated);
    }

    [Fact]
    public async Task 供應商批號_起點批在無權限的廠_只留邊界節點_不展開()
    {
        var src = new InMemoryTraceMovementSource(new[] { M("IO", "Production", -1, "SL9", "RM", "R9", 10m, wo: "WOX", plant: "P2") });
        var g = await WalkSup([S("RM", "R1", 5m, "GR1"), S("RM", "R9", 10m, "GR9", plant: "P2")], [], src: src);

        var other = Assert.Single(g.Nodes, n => n.Kind == TraceNodeKind.OtherPlant);
        Assert.Null(other.PlantId);
        Assert.Null(other.LotNo);
        Assert.Equal(10m, Edge(g, g.RootId, other.Id).Qty);
        Assert.Null(g.FindNode(L("RM", "R9", "P2")));
        Assert.Null(g.FindNode(W("WOX", "P2")));
    }

    [Fact]
    public async Task 供應商批號_深度從根算起_起點批在第一層()
    {
        var moves = new[] { M("IO", "Production", -1, "SL1", "RM", "R1", 10m, wo: "WOA") };
        var g = await WalkSup([S("RM", "R1", 10m, "GR1")], moves, maxDepth: 1);
        Assert.True(g.Truncated);
        Assert.True(g.Node(L("RM", "R1")).Has(TraceNodeFlags.Truncated));
        Assert.Null(g.FindNode(W("WOA")));

        var g2 = await WalkSup([S("RM", "R1", 10m, "GR1")], moves, maxDepth: 2);
        Assert.NotNull(g2.FindNode(W("WOA")));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(LotTraceRules.MaxAllowedDepth + 1)]
    public async Task 供應商批號_深度超出範圍_丟例外(int depth)
        => await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => WalkSup([S("RM", "R1", 1m, "GR1")], [], maxDepth: depth));
}
