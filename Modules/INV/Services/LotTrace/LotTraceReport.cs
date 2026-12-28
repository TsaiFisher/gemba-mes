namespace SmartFactory.MES.Modules.INV.Services.LotTrace
{
    // 批號追溯畫面與召回範圍報表（lot-traceability-a1.md F1–F3，第 6 步）的結果型別。
    // 與 LotTraceModel.cs 同理一律 readonly record struct：R5b 只掃 class，這些是查詢結果、不是表單。

    /// <summary>
    /// 追溯樹的一列（畫面、列印、匯出共用同一份攤平結果，三處不會各畫各的）。
    /// </summary>
    /// <param name="Level">0＝起點。</param>
    /// <param name="Node">這一列的節點。</param>
    /// <param name="Via">連到上一層的邊（起點為 null）。反向追溯時邊由這一列指向上一層，正向追溯時由上一層指向這一列。</param>
    /// <param name="AlreadyShown">
    /// 這個節點在樹的前面已經展開過（同一張工單用了兩批同料、重工繞回來……）。
    /// 只顯示一列「見上方」，不再展開：追溯圖是有向圖不是樹，照實展開會重複甚至無窮。
    /// </param>
    /// <param name="IsLast">這一列是不是上一層的最後一個子節點（畫「└─」而不是「├─」）。</param>
    /// <param name="Rails">
    /// 第 1..Level-1 層各自還有沒有後續的兄弟節點（畫「│」或空白）。長度＝Level-1（起點與第一層為空）。
    /// 樹狀線由攤平這裡決定，畫面、列印、匯出只照著畫，不各自推算。
    /// </param>
    public readonly record struct TraceTreeRow(int Level, TraceNode Node, TraceEdge? Via, bool AlreadyShown,
        bool IsLast, IReadOnlyList<bool> Rails)
    {
        /// <summary>樹狀線前綴（例：「│  ├─ 」）。起點為空字串。</summary>
        public string Guide =>
            Level == 0 ? "" : string.Concat(Rails.Select(r => r ? "│\u00A0\u00A0" : "\u00A0\u00A0\u00A0")) + (IsLast ? "└─\u00A0" : "├─\u00A0");
    }

    /// <summary>召回範圍「已出貨」：一張出貨單或銷退單在某一批上的淨量。</summary>
    /// <param name="Qty">出貨為正、銷退為負；同一客戶同一批的列加總＝追溯圖上那條邊的淨量。</param>
    public readonly record struct RecallShippedRow(
        string PlantId, string CustomerCode, string DocNo, bool IsReturn, string? SalesOrderId, DateOnly? DocDate,
        string ProductCode, string LotNo, decimal Qty);

    /// <summary>召回範圍「仍在庫」：讀 <c>Inventory</c> 的現存量，不由異動加總推算（F3）。</summary>
    /// <param name="ContainerIds">這一批目前綁定的箱號。箱子不記儲位（container-tracking.md §9），所以是批層級的資訊。</param>
    public readonly record struct RecallInStockRow(
        string PlantId, string? WhCode, string LocationCode, string ProductCode, string LotNo,
        IReadOnlyList<string> ContainerIds, decimal QtyOnHand);

    /// <summary>召回範圍「仍在製」：還沒結案的工單。</summary>
    /// <param name="Status">查不到工單（例如資料權限看不到）時為 null——仍列入，寧寬勿漏。</param>
    /// <param name="NetInput">追溯到的批號投入這張工單的淨量（發料減退料、含作廢沖回）。</param>
    /// <param name="OutputSoFar">這張工單到目前的淨產出（D9 工單層級全連，不按比例分配）。</param>
    public readonly record struct RecallInProcessRow(
        string PlantId, string WorkOrderId, string? ProductCode, SmartFactory.MES.Modules.MFG.Models.WorkOrderStatus? Status,
        decimal NetInput, decimal OutputSoFar, IReadOnlyList<string> Processors);

    /// <summary>「已離開」的種類。</summary>
    public enum RecallDepartedKind
    {
        /// <summary>報廢。</summary>
        Scrap,
        /// <summary>退回供應商。</summary>
        ReturnedToSupplier,
        /// <summary>重工工單已結案、沒有任何產出：投入的量在重工中損失。</summary>
        ReworkLoss,
        /// <summary>一般工單已結案（或作廢）、沒有任何產出。</summary>
        ClosedWithoutOutput,
    }

    /// <summary>召回範圍「已離開」。</summary>
    public readonly record struct RecallDepartedRow(
        RecallDepartedKind Kind, string? PlantId, string? ProductCode, string? LotNo,
        string? PartnerCode, string? WorkOrderId, decimal Qty, IReadOnlyList<string> DocNos);

    /// <summary>「另列」的種類：範圍無法精確界定、需要人工判斷的部分。</summary>
    public enum RecallOtherKind
    {
        /// <summary>未管控批號（D6）：同品號不同來源已混在一起，無法精確界定範圍。</summary>
        NotLotControlled,
        /// <summary>追溯起始時間以前的異動（D5）：那部分無法再往後追。</summary>
        BeforeTraceStart,
        /// <summary>無權限的其他廠（D7）：只顯示品號與數量。</summary>
        OtherPlant,
        /// <summary>跨廠撥出、對方廠尚未撥入。</summary>
        InTransit,
        /// <summary>去向不在追溯範圍內的出庫（調整、盤虧、借出、樣品……）。</summary>
        Unlinked,
        /// <summary>到達深度上限、沒有展開（D8）。</summary>
        Truncated,
    }

    /// <summary>召回範圍「另列」。</summary>
    /// <param name="TypeCode">只有 <see cref="RecallOtherKind.Unlinked"/> 有值：異動單別。</param>
    public readonly record struct RecallOtherRow(
        RecallOtherKind Kind, string? PlantId, string? ProductCode, string? LotNo, string? TypeCode,
        decimal Qty, IReadOnlyList<string> DocNos);

    /// <summary>召回範圍報表（F3）：正向追溯圖的終點彙總成四區＋另列。</summary>
    public readonly record struct RecallScope(
        IReadOnlyList<RecallShippedRow> Shipped,
        IReadOnlyList<RecallInStockRow> InStock,
        IReadOnlyList<RecallInProcessRow> InProcess,
        IReadOnlyList<RecallDepartedRow> Departed,
        IReadOnlyList<RecallOtherRow> Other)
    {
        public static RecallScope Empty { get; } = new([], [], [], [], []);
    }

    /// <summary>把追溯圖攤平成畫面上的樹（純函式）。</summary>
    public static class TraceTreeFlattener
    {
        /// <summary>
        /// 深度優先：反向追溯的子節點是「流進來的來源」，正向是「流出去的去向」。
        /// 每個節點只展開一次，第二次出現標 <see cref="TraceTreeRow.AlreadyShown"/>（處理共用節點與循環）。
        /// 同一層依節點種類、再依 Id 排序，結果穩定。
        /// </summary>
        public static IReadOnlyList<TraceTreeRow> Flatten(TraceGraph graph)
        {
            var rows = new List<TraceTreeRow>();
            var root = graph.FindNode(graph.RootId);
            if (root is null) return rows;

            var nodes = graph.Nodes.ToDictionary(n => n.Id, StringComparer.Ordinal);
            var children = graph.Direction == TraceDirection.Backward
                ? graph.Edges.ToLookup(e => e.ToId, StringComparer.Ordinal)
                : graph.Edges.ToLookup(e => e.FromId, StringComparer.Ordinal);
            string ChildOf(TraceEdge e) => graph.Direction == TraceDirection.Backward ? e.FromId : e.ToId;

            var shown = new HashSet<string>(StringComparer.Ordinal);
            // 明確的堆疊（不用遞迴）：深度上限可以設到 100 層，鏈很長時不要賭呼叫堆疊
            // Rails：從祖先傳下來的「那一層還有沒有後續兄弟」；子節點的 Rails＝自己的 Rails＋「自己是不是最後一個」的反面
            var stack = new Stack<(string Id, int Level, TraceEdge? Via, bool IsLast, bool[] Rails)>();
            stack.Push((root.Value.Id, 0, null, true, []));
            while (stack.Count > 0)
            {
                var (id, level, via, isLast, rails) = stack.Pop();
                if (!nodes.TryGetValue(id, out var node)) continue;
                if (!shown.Add(id))
                {
                    rows.Add(new TraceTreeRow(level, node, via, AlreadyShown: true, isLast, rails));
                    continue;
                }
                rows.Add(new TraceTreeRow(level, node, via, AlreadyShown: false, isLast, rails));
                var childRails = level == 0 ? Array.Empty<bool>() : [.. rails, !isLast];

                var kids = children[id]
                    .Where(e => nodes.ContainsKey(ChildOf(e)))
                    .OrderBy(e => nodes[ChildOf(e)].Kind)
                    .ThenBy(e => ChildOf(e), StringComparer.Ordinal)
                    .ToList();
                // 堆疊後進先出：反著推，彈出時才是排好的順序
                for (int i = kids.Count - 1; i >= 0; i--)
                    stack.Push((ChildOf(kids[i]), level + 1, kids[i], i == kids.Count - 1, childRails));
            }
            return rows;
        }
    }
}
