using SmartFactory.MES.Modules.INV.Services.LotTrace;

namespace SmartFactory.MES.Modules.INV.ViewModels
{
    /// <summary>
    /// 批號追溯畫面、列印、匯出共用的結果（lot-traceability-a1.md F1–F3）。
    /// readonly record struct：唯讀查詢結果不是表單；R5b 只掃 class（見 LotTraceModel.cs 檔頭）。
    /// </summary>
    /// <param name="Start">實際追溯的起點（輸入箱號時是換算後的批號）。</param>
    /// <param name="ContainerId">使用者輸入的箱號；沒輸入為 null。</param>
    /// <param name="Recall">召回範圍；只有正向追溯有，反向是 <see cref="RecallScope.Empty"/>。</param>
    /// <param name="TraceStartLocal">追溯起始時間（使用者時區）；系統參數未設定時為 null。</param>
    /// <param name="QueriedAtLocal">查詢時間（使用者時區）——召回演練紀錄要能對時。</param>
    /// <param name="ProductNames">品號 → 品名。</param>
    /// <param name="PartnerNames">往來對象代碼 → 名稱。</param>
    /// <param name="SupplierCode">以「供應商＋供應商批號」查詢時的供應商（F5）；以批號或箱號查詢時為 null。</param>
    /// <param name="SupplierLotNo">以供應商批號查詢時的供應商批號；此時 <see cref="Start"/> 只有廠別，起點是根節點（供應商）底下的各個我方批。</param>
    /// <param name="SupplierLots">我方批 → 供應商批號（顯示用）。</param>
    public readonly record struct LotTraceVm(
        TraceLotKey Start,
        TraceDirection Direction,
        string? ContainerId,
        TraceGraph Graph,
        IReadOnlyList<TraceTreeRow> Tree,
        RecallScope Recall,
        DateTime? TraceStartLocal,
        DateTime QueriedAtLocal,
        string QueriedBy,
        IReadOnlyDictionary<string, string> ProductNames,
        IReadOnlyDictionary<string, string> PartnerNames,
        string? SupplierCode,
        string? SupplierLotNo,
        IReadOnlyDictionary<TraceLotKey, IReadOnlyList<string>> SupplierLots)
    {
        public bool IsSupplierLotQuery => SupplierLotNo != null;

        /// <summary>以供應商批號查詢時，對到的我方批數（根節點連出的邊數）。</summary>
        public int StartLotCount => Graph.EdgesFrom(Graph.RootId).Count(e => e.Kind == TraceEdgeKind.PartnerInflow);

        /// <summary>某個批號節點的供應商批號（多個以「、」分隔）；沒有回空字串。</summary>
        public string SupplierLotsOf(TraceNode n) =>
            n.Kind == TraceNodeKind.Lot && SupplierLots.TryGetValue(new TraceLotKey(n.PlantId ?? "", n.ProductCode ?? "", n.LotNo ?? ""), out var v)
                ? string.Join("、", v) : "";

        public string SupplierLotsOf(string plantId, string productCode, string lotNo) =>
            SupplierLots.TryGetValue(new TraceLotKey(plantId, productCode, lotNo), out var v) ? string.Join("、", v) : "";

        public string ProductName(string? code) =>
            code != null && ProductNames.TryGetValue(code, out var n) ? n : "";

        public string PartnerName(string? code) =>
            code != null && PartnerNames.TryGetValue(code, out var n) ? n : "";
    }
}
