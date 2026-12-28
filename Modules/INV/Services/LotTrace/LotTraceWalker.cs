namespace SmartFactory.MES.Modules.INV.Services.LotTrace
{
    /// <summary>
    /// 走訪要用的異動來源。走訪本身不碰資料庫：每一層呼叫這裡<b>一次批次查詢</b>（D8），
    /// 正式環境由 <see cref="EfTraceMovementSource"/> 查 StockMovement，單元測試用記憶體版（在測試專案）。
    /// 來源回傳<b>全部</b>符合的異動（含追溯起始時間以前的），起始時間的判斷在走訪裡做。
    /// </summary>
    public interface ITraceMovementSource
    {
        /// <summary>這些（廠, 品號, 批號）的所有異動。</summary>
        Task<IReadOnlyList<TraceMovement>> ByLotsAsync(IReadOnlyCollection<TraceLotKey> lots, CancellationToken ct);
        /// <summary>帶這些工單號的所有異動。</summary>
        Task<IReadOnlyList<TraceMovement>> ByWorkOrdersAsync(IReadOnlyCollection<TraceWorkOrderKey> workOrders, CancellationToken ct);
        /// <summary>這些單號的調撥異動（WP／WI／XP／XI，各廠），用來找撥出撥入的另一邊（D4）。</summary>
        Task<IReadOnlyList<TraceMovement>> ByTransferDocsAsync(IReadOnlyCollection<string> docNos, CancellationToken ct);
    }

    /// <summary>
    /// 追溯的判定規則（D4、D6、D9）。寫成具名常數與小函式，不散在查詢與走訪裡：
    /// 規則一改，測試要能精確指出是哪一條。
    /// </summary>
    public static class LotTraceRules
    {
        /// <summary>
        /// 預設深度（批與工單各算一層）。30 層＝10 階 BOM 加上收貨、出貨與幾次換批號調撥仍走得完
        /// （lot-traceability-a1.md §10.7：50 萬筆異動下 20 → 30 只多約 10 ms；2026-12-21 由 20 調高）。
        /// </summary>
        public const int DefaultMaxDepth = 30;
        public const int MaxAllowedDepth = 100;

        /// <summary>同廠調撥撥出／撥入（InventoryPostingService.PostSamePlantTransferAsync 寫死的單別）。</summary>
        public const string SamePlantTransferOut = "WP";
        public const string SamePlantTransferIn  = "WI";
        /// <summary>跨廠調撥撥出／撥入（PostCrossPlantShipAsync／PostCrossPlantReceiveAsync）。</summary>
        public const string CrossPlantShip    = "XP";
        public const string CrossPlantReceive = "XI";

        /// <summary>報廢類別：一律是終點。帶了工單號（NCR 製程檢驗報廢）也不算工單的投入。</summary>
        public const string ScrapCategory = "Scrap";
        /// <summary>銷售類別：往來對象是客戶；其餘有往來對象的都視為供應商（含委外加工廠）。</summary>
        public const string SalesCategory = "Sales";

        public static readonly IReadOnlyList<string> TransferTypeCodes =
            new[] { SamePlantTransferOut, SamePlantTransferIn, CrossPlantShip, CrossPlantReceive };

        public static bool IsTransfer(in TraceMovement m) =>
            m.TypeCode is SamePlantTransferOut or SamePlantTransferIn or CrossPlantShip or CrossPlantReceive;

        public static bool IsScrap(in TraceMovement m) => m.TypeCategory == ScrapCategory;

        /// <summary>D9：參與工單淨投入／淨產出計算的異動——有工單號、不是報廢、不是調撥。</summary>
        public static bool IsWorkOrderLinked(in TraceMovement m) =>
            !string.IsNullOrEmpty(m.WorkOrderId) && !IsScrap(m) && !IsTransfer(m);

        /// <summary>和往來對象之間的交接——有往來對象、但不屬於工單（委外收發屬於工單，加工廠記在工單節點）。</summary>
        public static bool IsPartnerFlow(in TraceMovement m) =>
            !string.IsNullOrEmpty(m.PartnerCode) && !IsWorkOrderLinked(m) && !IsScrap(m) && !IsTransfer(m);

        /// <summary>D6：批號空字串＝未管控批號，不再展開。</summary>
        public static bool IsLotControlled(in TraceLotKey k) => !string.IsNullOrEmpty(k.LotNo);

        /// <summary>D5：追溯起始時間以前的異動不納入（以 UTC 的 CreatedAt 比較，不用業務日期）。</summary>
        public static bool IsBeforeTraceStart(in TraceMovement m, DateTime traceStartUtc) => m.CreatedAtUtc < traceStartUtc;

        /// <summary>
        /// D4 配對鍵：撥出與撥入以「單號＋行號」配對。同廠要同廠，跨廠則是另一廠。
        /// 若日後調撥改成撥出、撥入行號不同，這裡要改，而且 LotTraceWalkerTests 的配對測試會紅。
        /// </summary>
        public static bool IsTransferCounterpart(in TraceMovement leg, in TraceMovement other) =>
            other.DocNo == leg.DocNo && other.DocLineNo == leg.DocLineNo && other.TypeCode == CounterpartCode(leg.TypeCode)
            && (leg.TypeCode is SamePlantTransferOut or SamePlantTransferIn
                ? other.PlantId == leg.PlantId
                : other.PlantId != leg.PlantId);

        public static string CounterpartCode(string typeCode) => typeCode switch
        {
            SamePlantTransferOut => SamePlantTransferIn,
            SamePlantTransferIn  => SamePlantTransferOut,
            CrossPlantShip       => CrossPlantReceive,
            CrossPlantReceive    => CrossPlantShip,
            _ => throw new ArgumentOutOfRangeException(nameof(typeCode), typeCode, null),
        };
    }

    /// <summary>
    /// 批號追溯的走訪（D8）：廣度優先、每層一次批次查詢、以（廠, 品號, 批號）與（廠, 工單）做已訪問集合處理循環、
    /// 深度上限標示「已截斷」。走訪裡沒有資料庫：輸入是 <see cref="ITraceMovementSource"/> 回的異動，輸出是追溯圖。
    /// </summary>
    public static class LotTraceWalker
    {
        /// <param name="start">起點批號。</param>
        /// <param name="direction">反向（來源）或正向（去向）。</param>
        /// <param name="traceStartUtc">追溯起始時間（D5）；以前的異動不納入，只在節點上註記。</param>
        /// <param name="allowedPlants">使用者有權限的廠（D7）；不在其中的廠只產生邊界節點、不展開。</param>
        /// <param name="source">異動來源。</param>
        /// <param name="maxDepth">深度上限（層數，批與工單各算一層）。</param>
        public static async Task<TraceGraph> WalkAsync(
            TraceLotKey start, TraceDirection direction, DateTime traceStartUtc,
            IReadOnlySet<string> allowedPlants, ITraceMovementSource source,
            int maxDepth = LotTraceRules.DefaultMaxDepth, CancellationToken ct = default)
        {
            if (maxDepth < 1 || maxDepth > LotTraceRules.MaxAllowedDepth)
                throw new ArgumentOutOfRangeException(nameof(maxDepth), maxDepth, null);

            var g = new GraphBuilder(direction, allowedPlants);
            var rootId = TraceNodeIds.Lot(start);

            if (!allowedPlants.Contains(start.PlantId))
            {
                // 起點本身就在無權限的廠：只回一個邊界節點，不查任何異動。
                var boundary = g.OtherPlant(start.PlantId, start.ProductCode, 0);
                return g.Build(boundary, traceStartUtc, maxDepth, truncated: false);
            }

            g.LotNode(start, 0);
            var truncated = await ExpandAsync(g, new List<TraceLotKey> { start }, 0, direction, traceStartUtc, source, maxDepth, ct);
            return g.Build(rootId, traceStartUtc, maxDepth, truncated);
        }

        /// <summary>
        /// 供應商批號起點（F5、§10.8）：以供應商為根、同時從多個我方批號**正向**走訪，產出一張合併的追溯圖。
        /// 供應商的一個批常對到我方好幾個批（分次收貨、分批上架），召回要的是全部的影響範圍。
        ///
        /// <para>根是供應商節點（第 0 層），每個起點批是第 1 層，根到起點批是「收進」的邊（數量與單據由呼叫端給，
        /// 即對到這個供應商批號的那幾筆收貨）。起點批若又退回同一個供應商，會出現批 → 供應商的邊，
        /// 樹狀展開時那個供應商標「見上方」——那正是「這批有一部分退回去了」。</para>
        ///
        /// <para>呼叫端只該給有權限的廠的批（D7）；萬一給了，該批換成「其他廠」邊界節點、不展開。</para>
        /// </summary>
        public static async Task<TraceGraph> WalkFromSupplierAsync(
            string supplierCode, IReadOnlyList<SupplierLotStart> starts, DateTime traceStartUtc,
            IReadOnlySet<string> allowedPlants, ITraceMovementSource source,
            int maxDepth = LotTraceRules.DefaultMaxDepth, CancellationToken ct = default)
        {
            if (maxDepth < 1 || maxDepth > LotTraceRules.MaxAllowedDepth)
                throw new ArgumentOutOfRangeException(nameof(maxDepth), maxDepth, null);
            ArgumentException.ThrowIfNullOrWhiteSpace(supplierCode);

            var g = new GraphBuilder(TraceDirection.Forward, allowedPlants);
            var rootId = g.PartnerNode(supplierCode, customer: false, 0);
            var frontier = new List<TraceLotKey>();
            foreach (var s in starts)
            {
                var to = g.IsAllowed(s.Lot.PlantId) ? g.LotNode(s.Lot, 1) : g.OtherPlant(s.Lot.PlantId, s.Lot.ProductCode, 1);
                g.Edge(rootId, to, TraceEdgeKind.PartnerInflow, s.Qty, s.DocNos);
                if (g.IsAllowed(s.Lot.PlantId)) frontier.Add(s.Lot);
            }
            var truncated = await ExpandAsync(g, frontier, 1, TraceDirection.Forward, traceStartUtc, source, maxDepth, ct);
            return g.Build(rootId, traceStartUtc, maxDepth, truncated);
        }

        /// <summary>廣度優先展開（D8）。<paramref name="startDepth"/> 是起點批所在的層；回傳是否到達深度上限。</summary>
        private static async Task<bool> ExpandAsync(
            GraphBuilder g, List<TraceLotKey> frontierLots, int startDepth, TraceDirection direction, DateTime traceStartUtc,
            ITraceMovementSource source, int maxDepth, CancellationToken ct)
        {
            var visitedLots = new HashSet<TraceLotKey>();
            var visitedWos  = new HashSet<TraceWorkOrderKey>();
            var frontierWos  = new List<TraceWorkOrderKey>();
            var truncated = false;

            for (var depth = startDepth; frontierLots.Count > 0 || frontierWos.Count > 0; depth++)
            {
                // 未管控批號：標記、不展開（D6）
                foreach (var k in frontierLots.Where(k => !LotTraceRules.IsLotControlled(k)))
                    g.Flag(TraceNodeIds.Lot(k), TraceNodeFlags.NotLotControlled);

                var lots = frontierLots.Where(k => LotTraceRules.IsLotControlled(k)).Where(k => !visitedLots.Contains(k)).Distinct().ToList();
                var wos  = frontierWos.Where(k => !visitedWos.Contains(k)).Distinct().ToList();
                if (lots.Count == 0 && wos.Count == 0) break;

                if (depth >= maxDepth)
                {
                    // 到達上限：不靜默停止，節點與整張圖都標示已截斷
                    foreach (var k in lots) g.Flag(TraceNodeIds.Lot(k), TraceNodeFlags.Truncated);
                    foreach (var k in wos)  g.Flag(TraceNodeIds.WorkOrder(k), TraceNodeFlags.Truncated);
                    truncated = true;
                    break;
                }

                visitedLots.UnionWith(lots);
                visitedWos.UnionWith(wos);

                // 每層至多三次批次查詢：批、工單、調撥的另一邊
                var lotMoves = lots.Count == 0 ? Array.Empty<TraceMovement>() : await source.ByLotsAsync(lots, ct);
                var woMoves  = wos.Count  == 0 ? Array.Empty<TraceMovement>() : await source.ByWorkOrdersAsync(wos, ct);

                var lotSet = lots.ToHashSet();
                var byLot = lotMoves.Where(m => lotSet.Contains(m.Lot)).GroupBy(m => m.Lot).ToDictionary(x => x.Key, x => x.ToList());

                var wantLegs = direction == TraceDirection.Backward
                    ? new[] { LotTraceRules.SamePlantTransferIn, LotTraceRules.CrossPlantReceive }
                    : new[] { LotTraceRules.SamePlantTransferOut, LotTraceRules.CrossPlantShip };
                var transferDocs = lotMoves
                    .Where(m => lotSet.Contains(m.Lot) && wantLegs.Contains(m.TypeCode) && !LotTraceRules.IsBeforeTraceStart(m, traceStartUtc))
                    .Select(m => m.DocNo).Distinct().ToList();
                var transferMoves = transferDocs.Count == 0 ? Array.Empty<TraceMovement>() : await source.ByTransferDocsAsync(transferDocs, ct);

                var nextLots = new List<TraceLotKey>();
                var nextWos  = new List<TraceWorkOrderKey>();
                foreach (var k in lots)
                    ExpandLot(g, k, byLot.GetValueOrDefault(k) ?? new List<TraceMovement>(), transferMoves,
                        direction, traceStartUtc, depth, nextLots, nextWos);
                foreach (var k in wos)
                    ExpandWorkOrder(g, k, woMoves.Where(m => m.PlantId == k.PlantId && m.WorkOrderId == k.WorkOrderId).ToList(),
                        direction, traceStartUtc, depth, nextLots);

                frontierLots = nextLots;
                frontierWos  = nextWos;
            }
            return truncated;
        }

        // ── 批號節點的展開 ───────────────────────────────────────────────

        private static void ExpandLot(GraphBuilder g, TraceLotKey lot, List<TraceMovement> moves, IReadOnlyList<TraceMovement> transferMoves,
            TraceDirection dir, DateTime traceStartUtc, int depth, List<TraceLotKey> nextLots, List<TraceWorkOrderKey> nextWos)
        {
            var lotId = TraceNodeIds.Lot(lot);
            var sign = dir == TraceDirection.Backward ? 1 : -1;   // 反向看淨入、正向看淨出

            var pre = moves.Where(m => LotTraceRules.IsBeforeTraceStart(m, traceStartUtc)).ToList();
            if (pre.Count > 0) g.BeforeTraceStart(lotId, pre.Sum(m => m.SignedQty));
            var post = moves.Where(m => !LotTraceRules.IsBeforeTraceStart(m, traceStartUtc)).ToList();

            // 工單：反向＝這一批是哪張工單的淨產出；正向＝這一批是哪張工單的淨投入（D9，含退料與作廢沖回）
            foreach (var wo in post.Where(m => LotTraceRules.IsWorkOrderLinked(m)).GroupBy(m => m.WorkOrderId!))
            {
                var net = wo.Sum(m => m.SignedQty) * sign;
                if (net <= 0m) continue;
                var key = new TraceWorkOrderKey(lot.PlantId, wo.Key);
                var woId = g.WorkOrderNode(key, depth + 1);
                if (dir == TraceDirection.Backward) g.Edge(woId, lotId, TraceEdgeKind.WorkOrderOutput, net, Docs(wo));
                else                                g.Edge(lotId, woId, TraceEdgeKind.WorkOrderInput, net, Docs(wo));
                nextWos.Add(key);
            }

            // 往來對象：淨收進（收貨減退貨）或淨送出（出貨減銷退）；同一對象兩個方向互相抵銷
            foreach (var p in post.Where(m => LotTraceRules.IsPartnerFlow(m)).GroupBy(m => m.PartnerCode!))
            {
                var net = p.Sum(m => m.SignedQty) * sign;
                if (net <= 0m) continue;
                var isCustomer = p.Any(m => m.TypeCategory == LotTraceRules.SalesCategory);
                var pid = g.PartnerNode(p.Key, isCustomer, depth + 1);
                if (dir == TraceDirection.Backward) g.Edge(pid, lotId, TraceEdgeKind.PartnerInflow, net, Docs(p));
                else                                g.Edge(lotId, pid, TraceEdgeKind.PartnerOutflow, net, Docs(p));
            }

            // 報廢：只在正向是終點（反向時報廢不是來源）
            if (dir == TraceDirection.Forward)
            {
                var scrap = post.Where(m => LotTraceRules.IsScrap(m) && !LotTraceRules.IsTransfer(m)).ToList();
                var net = -scrap.Sum(m => m.SignedQty);
                if (net > 0m) g.Edge(lotId, g.ScrapNode(lot.PlantId, depth + 1), TraceEdgeKind.Scrap, net, Docs(scrap));
            }

            // 調撥（D4）：以單號＋行號找另一邊
            var legCodes = dir == TraceDirection.Backward
                ? new[] { LotTraceRules.SamePlantTransferIn, LotTraceRules.CrossPlantReceive }
                : new[] { LotTraceRules.SamePlantTransferOut, LotTraceRules.CrossPlantShip };
            var unmatchedTransfer = new List<TraceMovement>();
            foreach (var leg in post.Where(m => legCodes.Contains(m.TypeCode)).GroupBy(m => (m.TypeCode, m.DocNo, m.DocLineNo)))
            {
                var legNet = leg.Sum(m => m.SignedQty) * sign;
                if (legNet <= 0m) continue;                     // 作廢沖回後淨量為零：這次調撥不算
                var first = leg.First();
                var others = transferMoves.Where(o => LotTraceRules.IsTransferCounterpart(first, o)).ToList();
                // 另一邊依批分組取淨量（另一邊也可能被作廢）
                var counterparts = others.GroupBy(o => o.Lot)
                    .Select(x => (Lot: x.Key, Net: x.Sum(o => o.SignedQty) * -sign, Docs: Docs(x)))
                    .Where(x => x.Net > 0m).ToList();
                var isCross = first.TypeCode is LotTraceRules.CrossPlantShip or LotTraceRules.CrossPlantReceive;

                if (counterparts.Count == 0)
                {
                    if (isCross && dir == TraceDirection.Forward)
                        g.Edge(lotId, g.InTransitNode(lot.PlantId, first.DocNo, depth + 1), TraceEdgeKind.InTransit, legNet, Docs(leg));
                    else
                        unmatchedTransfer.AddRange(leg);
                    continue;
                }
                foreach (var c in counterparts)
                {
                    if (!isCross && c.Lot == lot) continue;     // 同廠同批＝只是換儲位，不是邊
                    var kind = isCross ? TraceEdgeKind.CrossPlant : TraceEdgeKind.LotChange;
                    var qty = dir == TraceDirection.Backward ? legNet : c.Net;   // D4：數量取撥入那一邊
                    string otherId;
                    if (!g.IsAllowed(c.Lot.PlantId))
                        otherId = g.OtherPlant(c.Lot.PlantId, c.Lot.ProductCode, depth + 1);
                    else
                    {
                        otherId = g.LotNode(c.Lot, depth + 1);
                        nextLots.Add(c.Lot);
                    }
                    var docs = Docs(leg).Concat(c.Docs).Distinct().OrderBy(d => d, StringComparer.Ordinal).ToList();
                    if (dir == TraceDirection.Backward) g.Edge(otherId, lotId, kind, qty, docs);
                    else                                g.Edge(lotId, otherId, kind, qty, docs);
                }
            }

            // 接不上任何追溯關係的進出（調整、盤盈虧、借出、樣品、找不到另一邊的調撥）：依單別彙總註記
            var unlinked = post.Where(m => !LotTraceRules.IsWorkOrderLinked(m) && !LotTraceRules.IsPartnerFlow(m)
                                           && !LotTraceRules.IsScrap(m) && !LotTraceRules.IsTransfer(m))
                               .Concat(unmatchedTransfer);
            foreach (var u in unlinked.GroupBy(m => m.TypeCode))
            {
                var net = u.Sum(m => m.SignedQty);
                if (net * sign > 0m) g.Unlinked(lotId, new TraceUnlinkedFlow(u.Key, net, Docs(u)));
            }
        }

        // ── 工單節點的展開 ───────────────────────────────────────────────

        private static void ExpandWorkOrder(GraphBuilder g, TraceWorkOrderKey wo, List<TraceMovement> moves,
            TraceDirection dir, DateTime traceStartUtc, int depth, List<TraceLotKey> nextLots)
        {
            var woId = TraceNodeIds.WorkOrder(wo);
            var linked = moves.Where(m => LotTraceRules.IsWorkOrderLinked(m) && !LotTraceRules.IsBeforeTraceStart(m, traceStartUtc)).ToList();

            g.Processors(woId, linked.Where(m => !string.IsNullOrEmpty(m.PartnerCode)).Select(m => m.PartnerCode!));

            // D9：每一批依工單淨量判斷投入（負）或產出（正）——發料減退料、含作廢沖回
            var byLot = linked.GroupBy(m => m.Lot).Select(x => (Lot: x.Key, Net: x.Sum(m => m.SignedQty), Docs: Docs(x))).ToList();
            if (!byLot.Any(x => x.Net > 0m)) g.Flag(woId, TraceNodeFlags.NoOutputYet);

            foreach (var x in byLot)
            {
                if (dir == TraceDirection.Backward && x.Net < 0m)
                {
                    var id = g.LotNode(x.Lot, depth + 1);
                    g.Edge(id, woId, TraceEdgeKind.WorkOrderInput, -x.Net, x.Docs);
                    nextLots.Add(x.Lot);
                }
                else if (dir == TraceDirection.Forward && x.Net > 0m)
                {
                    var id = g.LotNode(x.Lot, depth + 1);
                    g.Edge(woId, id, TraceEdgeKind.WorkOrderOutput, x.Net, x.Docs);
                    nextLots.Add(x.Lot);
                }
            }
        }

        private static List<string> Docs(IEnumerable<TraceMovement> ms) =>
            ms.Select(m => m.DocNo).Distinct().OrderBy(d => d, StringComparer.Ordinal).ToList();

        // ── 圖的累積（private nested：不是對外型別） ─────────────────────

        private sealed class NodeBuilder
        {
            public string Id = "";
            public TraceNodeKind Kind;
            public int Depth;
            public string? PlantId, ProductCode, LotNo, WorkOrderId, PartnerCode;
            public TraceNodeFlags Flags;
            public decimal BeforeStartNet;
            public readonly List<TraceUnlinkedFlow> Unlinked = new();
            public readonly SortedSet<string> Processors = new(StringComparer.Ordinal);
        }

        private sealed class GraphBuilder
        {
            private readonly TraceDirection _dir;
            private readonly IReadOnlySet<string> _allowed;
            private readonly Dictionary<string, NodeBuilder> _nodes = new();
            private readonly Dictionary<(string, string, TraceEdgeKind), TraceEdge> _edges = new();
            private readonly Dictionary<(string Plant, string Product), string> _otherPlantIds = new();

            public GraphBuilder(TraceDirection dir, IReadOnlySet<string> allowed) { _dir = dir; _allowed = allowed; }

            public bool IsAllowed(string plantId) => _allowed.Contains(plantId);

            private NodeBuilder Get(string id, TraceNodeKind kind, int depth, Action<NodeBuilder> init)
            {
                if (_nodes.TryGetValue(id, out var n)) { if (depth < n.Depth) n.Depth = depth; return n; }
                n = new NodeBuilder { Id = id, Kind = kind, Depth = depth };
                init(n);
                _nodes[id] = n;
                return n;
            }

            public string LotNode(TraceLotKey k, int depth) =>
                Get(TraceNodeIds.Lot(k), TraceNodeKind.Lot, depth, n => { n.PlantId = k.PlantId; n.ProductCode = k.ProductCode; n.LotNo = k.LotNo; }).Id;

            public string WorkOrderNode(TraceWorkOrderKey k, int depth) =>
                Get(TraceNodeIds.WorkOrder(k), TraceNodeKind.WorkOrder, depth, n => { n.PlantId = k.PlantId; n.WorkOrderId = k.WorkOrderId; }).Id;

            public string PartnerNode(string code, bool customer, int depth) =>
                Get(customer ? TraceNodeIds.Customer(code) : TraceNodeIds.Supplier(code),
                    customer ? TraceNodeKind.Customer : TraceNodeKind.Supplier, depth, n => n.PartnerCode = code).Id;

            public string ScrapNode(string plantId, int depth) =>
                Get(TraceNodeIds.Scrap(plantId), TraceNodeKind.Scrap, depth, n => n.PlantId = plantId).Id;

            public string InTransitNode(string plantId, string docNo, int depth) =>
                Get(TraceNodeIds.InTransit(plantId, docNo), TraceNodeKind.InTransit, depth, n => n.PlantId = plantId).Id;

            /// <summary>D7 邊界節點：只留品號，廠與批號都不帶。</summary>
            public string OtherPlant(string plantId, string productCode, int depth)
            {
                if (!_otherPlantIds.TryGetValue((plantId, productCode), out var id))
                    _otherPlantIds[(plantId, productCode)] = id = TraceNodeIds.OtherPlant(_otherPlantIds.Count + 1);
                return Get(id, TraceNodeKind.OtherPlant, depth, n => n.ProductCode = productCode).Id;
            }

            public void Flag(string id, TraceNodeFlags f) { if (_nodes.TryGetValue(id, out var n)) n.Flags |= f; }

            public void BeforeTraceStart(string id, decimal net)
            {
                var n = _nodes[id];
                n.Flags |= TraceNodeFlags.BeforeTraceStart;
                n.BeforeStartNet = net;
            }

            public void Unlinked(string id, TraceUnlinkedFlow f) => _nodes[id].Unlinked.Add(f);

            public void Processors(string id, IEnumerable<string> codes) => _nodes[id].Processors.UnionWith(codes);

            public void Edge(string from, string to, TraceEdgeKind kind, decimal qty, IReadOnlyList<string> docs)
                => _edges.TryAdd((from, to, kind), new TraceEdge(from, to, kind, qty, docs));

            public TraceGraph Build(string rootId, DateTime traceStartUtc, int maxDepth, bool truncated) => new(
                rootId, _dir, traceStartUtc, maxDepth, truncated,
                _nodes.Values.OrderBy(n => n.Depth).ThenBy(n => n.Id, StringComparer.Ordinal)
                    .Select(n => new TraceNode(n.Id, n.Kind, n.Depth, n.PlantId, n.ProductCode, n.LotNo, n.WorkOrderId, n.PartnerCode,
                        n.Flags, n.BeforeStartNet, n.Unlinked.OrderBy(u => u.TypeCode, StringComparer.Ordinal).ToList(), n.Processors.ToList()))
                    .ToList(),
                _edges.Values.OrderBy(e => e.FromId, StringComparer.Ordinal).ThenBy(e => e.ToId, StringComparer.Ordinal).ThenBy(e => e.Kind).ToList());
        }
    }
}
