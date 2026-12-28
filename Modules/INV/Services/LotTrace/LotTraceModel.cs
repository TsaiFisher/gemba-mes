namespace SmartFactory.MES.Modules.INV.Services.LotTrace
{
    // 批號追溯（lot-traceability-a1.md §D4、D6–D9）的資料型別。
    //
    // 全部宣告成 readonly record struct：它們是走訪的輸入與結果值，不是表單模型。
    // 一致性框架 R5b 會掃 Modules 命名空間下所有 class 的值型別屬性、要求在資源檔有欄位名鍵；
    // struct 不在掃描範圍（見 ConventionTests），也正好表達「這是值、不是實體」。

    /// <summary>走訪方向。</summary>
    public enum TraceDirection
    {
        /// <summary>反向（F1）：這一批是從哪裡來的——往原料、供應商走。</summary>
        Backward,
        /// <summary>正向（F2）：這一批去了哪裡——往成品、客戶走。</summary>
        Forward,
    }

    /// <summary>追溯圖的節點種類。</summary>
    public enum TraceNodeKind
    {
        /// <summary>一個批號：（廠, 品號, 批號）。</summary>
        Lot,
        /// <summary>一張工單：投入與產出在這裡相連（D9）。</summary>
        WorkOrder,
        /// <summary>供應商（收貨來源、退貨去處）。</summary>
        Supplier,
        /// <summary>客戶（出貨去處，已扣銷退）。</summary>
        Customer,
        /// <summary>報廢（終點）。即使報廢異動帶了工單號，也不是工單的投入（lot-traceability-a1.md §10.3 第 1 點）。</summary>
        Scrap,
        /// <summary>跨廠撥出、對方廠尚未撥入（在途，終點）。</summary>
        InTransit,
        /// <summary>使用者無權限的其他廠（D7 邊界節點）：只顯示品號與數量，不顯示廠、批號、單號、往來對象。</summary>
        OtherPlant,
    }

    /// <summary>追溯圖的邊種類。</summary>
    public enum TraceEdgeKind
    {
        /// <summary>批 → 工單：工單的淨投入（發料減退料、含作廢沖回）。</summary>
        WorkOrderInput,
        /// <summary>工單 → 批：工單的淨產出。</summary>
        WorkOrderOutput,
        /// <summary>往來對象 → 批：淨收進（收貨減退貨）。</summary>
        PartnerInflow,
        /// <summary>批 → 往來對象：淨送出（出貨減銷退、退回供應商）。</summary>
        PartnerOutflow,
        /// <summary>同廠換批號：舊批 → 新批（D4，WP／WI 以單號＋行號配對）。</summary>
        LotChange,
        /// <summary>跨廠：甲廠的批 → 乙廠的同一批（D4，XP／XI 以單號＋行號配對）。</summary>
        CrossPlant,
        /// <summary>批 → 報廢。</summary>
        Scrap,
        /// <summary>批 → 在途（跨廠撥出未撥入）。</summary>
        InTransit,
    }

    /// <summary>節點註記。</summary>
    [Flags]
    public enum TraceNodeFlags
    {
        None = 0,
        /// <summary>批號是空字串（D6）：不同次進料已混在一起，不再展開。</summary>
        NotLotControlled = 1,
        /// <summary>這一批有追溯起始時間以前的異動（D5）：那部分無法再往前（或往後）追，不是錯誤。</summary>
        BeforeTraceStart = 2,
        /// <summary>到達深度上限，沒有展開（D8）。</summary>
        Truncated = 4,
        /// <summary>工單有投入、還沒有任何產出（正向追溯的「仍在製」）。</summary>
        NoOutputYet = 8,
    }

    /// <summary>走訪讀取的一筆庫存異動（StockMovement 的投影）。數量一律是正數，方向看 <see cref="Direction"/>。</summary>
    public readonly record struct TraceMovement(
        string PlantId, string TypeCode, string? TypeCategory, int Direction,
        string DocNo, int DocLineNo, string ProductCode, string LotNo, decimal StockQty,
        string? WorkOrderId, string? PartnerCode, DateTime CreatedAtUtc)
    {
        /// <summary>帶方向的數量：入庫為正、出庫為負。</summary>
        public decimal SignedQty => StockQty * Direction;
        public TraceLotKey Lot => new(PlantId, ProductCode, LotNo);
    }

    /// <summary>批號節點的鍵：（廠, 品號, 批號）。</summary>
    public readonly record struct TraceLotKey(string PlantId, string ProductCode, string LotNo);

    /// <summary>工單節點的鍵：（廠, 工單號）。</summary>
    public readonly record struct TraceWorkOrderKey(string PlantId, string WorkOrderId);

    /// <summary>
    /// 一批沒有追溯關係可接的進出（調整、盤盈虧、借出、樣品……），依單別彙總的淨量。
    /// 反向追溯列淨入（來源不明的量）、正向追溯列淨出（去向不在追溯範圍內的量）。
    /// </summary>
    public readonly record struct TraceUnlinkedFlow(string TypeCode, decimal NetQty, IReadOnlyList<string> DocNos);

    /// <summary>追溯圖的節點。依種類只有部分欄位有值；<see cref="TraceNodeKind.OtherPlant"/> 刻意不帶廠與批號。</summary>
    public readonly record struct TraceNode(
        string Id, TraceNodeKind Kind, int Depth,
        string? PlantId, string? ProductCode, string? LotNo, string? WorkOrderId, string? PartnerCode,
        TraceNodeFlags Flags, decimal BeforeTraceStartNetQty,
        IReadOnlyList<TraceUnlinkedFlow> UnlinkedFlows, IReadOnlyList<string> Processors)
    {
        public bool Has(TraceNodeFlags flag) => (Flags & flag) == flag;
    }

    /// <summary>
    /// 供應商批號起點的一個我方批（F5）：<see cref="Qty"/> 是對到該供應商批號的收貨淨量，<see cref="DocNos"/> 是那幾張收貨單。
    /// </summary>
    public readonly record struct SupplierLotStart(TraceLotKey Lot, decimal Qty, IReadOnlyList<string> DocNos);

    /// <summary>追溯圖的邊。<see cref="Qty"/> 一律為正數（淨量）；<see cref="DocNos"/> 是構成這條邊的單據。</summary>
    public readonly record struct TraceEdge(string FromId, string ToId, TraceEdgeKind Kind, decimal Qty, IReadOnlyList<string> DocNos);

    /// <summary>走訪結果。</summary>
    public readonly record struct TraceGraph(
        string RootId, TraceDirection Direction, DateTime TraceStartUtc, int MaxDepth, bool Truncated,
        IReadOnlyList<TraceNode> Nodes, IReadOnlyList<TraceEdge> Edges)
    {
        public TraceNode Node(string id) => Nodes.Single(n => n.Id == id);
        public TraceNode? FindNode(string id) => Nodes.Where(n => n.Id == id).Select(n => (TraceNode?)n).FirstOrDefault();
        public IEnumerable<TraceEdge> EdgesFrom(string id) => Edges.Where(e => e.FromId == id);
        public IEnumerable<TraceEdge> EdgesTo(string id) => Edges.Where(e => e.ToId == id);
    }

    /// <summary>節點 Id 的組法，集中一處（測試與畫面都用它，不各自拼字串）。</summary>
    public static class TraceNodeIds
    {
        public static string Lot(TraceLotKey k) => $"L|{k.PlantId}|{k.ProductCode}|{k.LotNo}";
        public static string WorkOrder(TraceWorkOrderKey k) => $"W|{k.PlantId}|{k.WorkOrderId}";
        public static string Supplier(string code) => $"S|{code}";
        public static string Customer(string code) => $"C|{code}";
        public static string Scrap(string plantId) => $"X|{plantId}";
        public static string InTransit(string plantId, string docNo) => $"T|{plantId}|{docNo}";
        /// <summary>
        /// 無權限廠的邊界節點（D7）：用流水號，<b>不把廠別代碼放進 Id</b>——Id 會進到畫面（資料屬性、連結），
        /// 放了等於把「不顯示廠別」繞過去。
        /// </summary>
        public static string OtherPlant(int seq) => $"O|{seq}";
    }
}
