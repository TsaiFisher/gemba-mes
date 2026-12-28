using Microsoft.EntityFrameworkCore;
using SmartFactory.MES.Data;

namespace SmartFactory.MES.Modules.INV.Services
{
    /// <summary>
    /// 過帳前查出追溯鍵 <c>WorkOrderId</c> 的共用查詢（lot-traceability-a1.md §D3）。
    ///
    /// <para>只處理「單據上沒有直接寫工單號、要經別的單據接回去」的情況：
    /// 委外採購單明細（<c>OutsourcePurchaseOrderLine.SourceWorkOrderId</c>）與派工單（<c>Dispatch.WorkOrderId</c>）。
    /// 單據自己就有工單號的（工單發退料、完工入庫、後沖）由呼叫端直接填，不經這裡。</para>
    ///
    /// <para>查不到或有歧義時一律回 <c>null</c>，不猜：鍵寫錯比沒寫更糟——沒寫的會被
    /// 第 5 步的 TRACE_KEY_MISSING 稽核列出來補，寫錯的會把兩張不相干的工單接成同一條追溯鏈，
    /// 召回範圍跟著錯而且沒有訊號。</para>
    /// </summary>
    internal static class TraceKeyLookup
    {
        /// <summary>MaterialSlip／GoodsReceipt 的 SourceDocType：來源是工單。</summary>
        public const string SourceWorkOrder = "WorkOrder";
        /// <summary>MaterialSlip／GoodsReceipt 的 SourceDocType：來源是委外採購單。</summary>
        public const string SourceOutsourcePurchaseOrder = "OutsourcePurchaseOrder";

        /// <summary>
        /// 委外採購單某一行的來源工單。<paramref name="opoLineNo"/> 為 null（舊資料或手工單沒記行號）時，
        /// 退回整張委外採購單只對應一張工單的情況；對應多張工單就回 null。
        /// </summary>
        public static async Task<string?> WorkOrderOfOutsourceOrderAsync(
            ApplicationDbContext db, string? outsourcePurchaseOrderId, int? opoLineNo = null, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(outsourcePurchaseOrderId)) return null;
            var lines = db.OutsourcePurchaseOrderLines.AsNoTracking()
                .Where(l => l.OutsourcePurchaseOrderId == outsourcePurchaseOrderId);
            if (opoLineNo.HasValue)
            {
                var one = await lines.Where(l => l.LineNo == opoLineNo.Value)
                    .Select(l => l.SourceWorkOrderId).FirstOrDefaultAsync(ct);
                return InventoryPostingService.TraceKey(one);
            }
            var distinct = await lines.Select(l => l.SourceWorkOrderId)
                .Where(w => w != null && w != "").Distinct().Take(2).ToListAsync(ct);
            return distinct.Count == 1 ? InventoryPostingService.TraceKey(distinct[0]) : null;
        }

        /// <summary>派工單所屬工單（NCR 來源 IPQC、委外發料單記了派工單時用）。</summary>
        public static async Task<string?> WorkOrderOfDispatchAsync(
            ApplicationDbContext db, string? dispatchId, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(dispatchId)) return null;
            var wo = await db.Dispatches.AsNoTracking()
                .Where(d => d.DispatchId == dispatchId)
                .Select(d => d.WorkOrderId).FirstOrDefaultAsync(ct);
            return InventoryPostingService.TraceKey(wo);
        }

        /// <summary>
        /// 依「來源類型＋來源單號」取工單：來源是工單就是它自己；來源是委外採購單就經明細接回
        /// （只對應一張工單時）。用於 MaterialSlip 與 GoodsReceipt 這類共用 SourceDocType/SourceDocId 的單據。
        /// </summary>
        public static async Task<string?> WorkOrderOfSourceAsync(
            ApplicationDbContext db, string? sourceDocType, string? sourceDocId, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(sourceDocId)) return null;
            return sourceDocType switch
            {
                SourceWorkOrder => InventoryPostingService.TraceKey(sourceDocId),
                SourceOutsourcePurchaseOrder => await WorkOrderOfOutsourceOrderAsync(db, sourceDocId, null, ct),
                _ => null,
            };
        }

        /// <summary>
        /// 庫存委外發退料單（INV OO/OR）的工單：派工單最準（一張派工單一張工單），
        /// 其次表頭手填的工單號——但那是自由文字欄位（畫面沒有驗證），<b>必須真的是一張工單才採用</b>；
        /// 最後經委外採購單接回（只對應一張工單時）。
        /// </summary>
        public static async Task<string?> WorkOrderOfOutsourceMaterialDocAsync(
            ApplicationDbContext db, string? dispatchId, string? workOrderCode, string? outsourcePurchaseOrderId,
            CancellationToken ct = default)
        {
            var byDispatch = await WorkOrderOfDispatchAsync(db, dispatchId, ct);
            if (byDispatch != null) return byDispatch;
            var typed = InventoryPostingService.TraceKey(workOrderCode);
            if (typed != null && await db.WorkOrders.AsNoTracking().AnyAsync(w => w.WorkOrderId == typed, ct))
                return typed;
            return await WorkOrderOfOutsourceOrderAsync(db, outsourcePurchaseOrderId, null, ct);
        }
    }
}
