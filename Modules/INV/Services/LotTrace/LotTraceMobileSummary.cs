namespace SmartFactory.MES.Modules.INV.Services.LotTrace
{
    // 手機追溯摘要（lot-traceability-a1.md F4 第二步、§10.9）。與 LotTraceModel.cs 同理一律 readonly record struct：
    // 是查詢結果，不是表單（R5b 只掃 class）。種類以字串回傳（列舉名稱），前端以它查字典，不依賴 JSON 的列舉設定。

    /// <summary>手機追溯摘要：起點、反向一層的來源、召回範圍的數字。明細一律到桌機「批號追溯」看。</summary>
    /// <param name="UnlinkedInQty">起點批沒有追溯關係可接的淨流入（調整、盤盈、借入……），來源不明的量。</param>
    /// <param name="BeforeTraceStartQty">起點批在追溯起始時間以前就有的量。</param>
    /// <param name="ForwardTruncated">正向走訪到達深度上限：召回範圍可能不完整，要到桌機看。</param>
    public readonly record struct LotTraceMobileSummary(
        TraceLotKey Start,
        IReadOnlyList<LotTraceMobileSource> Sources,
        decimal UnlinkedInQty,
        decimal BeforeTraceStartQty,
        LotTraceMobileRecall Recall,
        bool ForwardTruncated);

    /// <summary>
    /// 起點批的一個直接來源（反向第一層）。<see cref="Kind"/> 是 <see cref="TraceNodeKind"/> 名稱，
    /// <see cref="Relation"/> 是 <see cref="TraceEdgeKind"/> 名稱。來源是工單時，<see cref="Inputs"/> 列出那張工單投入的批——
    /// 「這批是哪張工單做的、用了哪些料」才回答得了現場最常問的問題；再往上就到桌機看。
    /// </summary>
    public readonly record struct LotTraceMobileSource(
        string Kind, string Relation, string? PlantId, string? ProductCode, string? LotNo,
        string? WorkOrderId, string? PartnerCode, decimal Qty, IReadOnlyList<string> DocNos,
        IReadOnlyList<LotTraceMobileInput> Inputs);

    /// <summary>工單來源的一筆投入。<see cref="Kind"/> 是批號或「其他廠」（無權限，只有品號與數量）。</summary>
    public readonly record struct LotTraceMobileInput(
        string Kind, string? ProductCode, string? LotNo, decimal Qty, bool NotLotControlled);

    /// <summary>召回範圍的數字（F3 五區各自的筆數）。</summary>
    /// <param name="Customers">已出貨、扣除銷退後仍有淨量的客戶數。</param>
    /// <param name="ShipmentDocs">出貨單張數（不含銷退單）。</param>
    /// <param name="InStockLocations">仍在庫的列數（廠／倉／儲位／批）。</param>
    /// <param name="InStockLots">仍在庫涉及的批數。</param>
    /// <param name="InProcessWorkOrders">仍在製的工單數。</param>
    /// <param name="Departed">已離開的筆數（報廢、退回供應商、重工損失、結案無產出）。</param>
    /// <param name="Other">另列、需人工確認的筆數。</param>
    public readonly record struct LotTraceMobileRecall(
        int Customers, int ShipmentDocs, int InStockLocations, int InStockLots,
        int InProcessWorkOrders, int Departed, int Other);

    /// <summary>把反向圖（深度 2）與正向召回範圍收成手機摘要（純函式）。</summary>
    public static class LotTraceMobileSummaryBuilder
    {
        /// <summary>反向走訪的深度：批（0）← 直接來源（1）← 來源是工單時它的投入批（2）。</summary>
        public const int BackwardDepth = 2;

        public static LotTraceMobileSummary Build(TraceLotKey start, TraceGraph backward, TraceGraph forward, RecallScope recall)
        {
            if (backward.Direction != TraceDirection.Backward) throw new ArgumentException("backward graph expected", nameof(backward));
            if (forward.Direction != TraceDirection.Forward) throw new ArgumentException("forward graph expected", nameof(forward));

            var root = backward.FindNode(backward.RootId);
            var sources = new List<LotTraceMobileSource>();
            if (root is { } r)
            {
                // 反向圖的邊照實際物流方向存（來源 → 起點），所以起點的來源是「指向它的邊」
                foreach (var e in backward.EdgesTo(r.Id))
                {
                    if (backward.FindNode(e.FromId) is not { } src) continue;
                    var inputs = src.Kind == TraceNodeKind.WorkOrder
                        ? backward.EdgesTo(src.Id)
                            .Where(i => i.Kind == TraceEdgeKind.WorkOrderInput)
                            .Select(i => backward.FindNode(i.FromId) is { } n
                                ? new LotTraceMobileInput(n.Kind.ToString(), n.ProductCode,
                                    n.Kind == TraceNodeKind.OtherPlant ? null : n.LotNo, i.Qty, n.Has(TraceNodeFlags.NotLotControlled))
                                : (LotTraceMobileInput?)null)
                            .OfType<LotTraceMobileInput>()
                            .OrderBy(i => i.ProductCode, StringComparer.Ordinal).ThenBy(i => i.LotNo, StringComparer.Ordinal)
                            .ToList()
                        : new List<LotTraceMobileInput>();
                    var other = src.Kind == TraceNodeKind.OtherPlant;   // D7：不帶廠、批號、單號、往來對象
                    sources.Add(new LotTraceMobileSource(
                        src.Kind.ToString(), e.Kind.ToString(),
                        other ? null : src.PlantId, src.ProductCode, other ? null : src.LotNo,
                        src.WorkOrderId, other ? null : src.PartnerCode, e.Qty,
                        other ? Array.Empty<string>() : e.DocNos, inputs));
                }
            }

            sources = sources
                .OrderBy(s => s.Kind, StringComparer.Ordinal)
                .ThenBy(s => s.WorkOrderId ?? s.PartnerCode ?? s.LotNo, StringComparer.Ordinal)
                .ToList();

            var customers = recall.Shipped.GroupBy(s => s.CustomerCode, StringComparer.Ordinal).Count(g => g.Sum(s => s.Qty) > 0);
            var summaryRecall = new LotTraceMobileRecall(
                Customers: customers,
                ShipmentDocs: recall.Shipped.Where(s => !s.IsReturn).Select(s => s.DocNo).Distinct(StringComparer.Ordinal).Count(),
                InStockLocations: recall.InStock.Count,
                InStockLots: recall.InStock.Select(s => (s.PlantId, s.ProductCode, s.LotNo)).Distinct().Count(),
                InProcessWorkOrders: recall.InProcess.Count,
                Departed: recall.Departed.Count,
                Other: recall.Other.Count);

            return new LotTraceMobileSummary(
                start, sources,
                UnlinkedInQty: root?.UnlinkedFlows.Sum(f => f.NetQty) ?? 0m,
                BeforeTraceStartQty: root?.BeforeTraceStartNetQty ?? 0m,
                summaryRecall, forward.Truncated);
        }
    }
}
