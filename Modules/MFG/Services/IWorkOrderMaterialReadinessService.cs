using SmartFactory.MES.Modules.MFG.Models;

namespace SmartFactory.MES.Modules.MFG.Services
{
    /// <summary>單一物料的備齊狀態（mfg-domain.md §21.5）。</summary>
    public enum MaterialLineReadiness
    {
        Ready = 0,             // 可用量足夠（或 Backflush 後沖、開工前不要求）
        PendingSubassembly = 1,// 下階半成品工單尚未完工
        Shortage = 2           // 可用量不足
    }

    /// <param name="RequiredQty">尚需備齊量＝需求 −（已發 − 已退），最小 0；自製半成品列為 0。</param>
    public record MaterialReadinessLine(
        string ProductCode,
        decimal RequiredQty,
        decimal AvailableQty,
        MaterialLineReadiness State);

    public record MaterialReadinessResult(
        MaterialReadinessStatus Overall,
        IReadOnlyList<MaterialReadinessLine> Lines);

    /// <summary>
    /// 物料備齊確認閘口（mfg-domain.md §21.5）：工單釋出且核准後、開工前，
    /// 逐料確認可用量（廠級＝在手 − Active 預留）與下階半成品完工狀態，
    /// 並把整體 <see cref="MaterialReadinessStatus"/> 寫回 WorkOrder。
    /// </summary>
    public interface IWorkOrderMaterialReadinessService
    {
        /// <summary>判定並寫回 <c>WorkOrder.MaterialReadinessStatus</c>（工單畫面「確認物料備齊」）。</summary>
        Task<MaterialReadinessResult> CheckAsync(string workOrderId, CancellationToken ct = default);

        /// <summary>
        /// 只判定、不寫回、不存檔（開工閘口 <see cref="MaterialGate"/> 用）。
        /// 開工途中存檔會在重試迴圈裡多出一次 SaveChanges，也可能把同一個 context 裡尚未完成的變更提早送出。
        /// </summary>
        Task<MaterialReadinessResult> EvaluateAsync(string workOrderId, CancellationToken ct = default);
    }
}
