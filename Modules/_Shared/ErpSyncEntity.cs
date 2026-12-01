namespace SmartFactory.MES.Models
{
    // 2026-11-23 自 Models/BaseEntity.cs 搬來：BaseEntity.cs 是 Core 檔，這兩個型別只有本專案用（FIN 單據拋轉 ERP），
    // 放在那裡讓它成了 Core 就地漂移（scripts/core-drift-baseline.txt）。命名空間維持 SmartFactory.MES.Models，呼叫端不必改。

    /// <summary>
    /// ERP 憑證同步狀態（§5.4）。
    /// </summary>
    public enum ErpSyncStatus
    {
        Pending  = 0,   // 待拋轉
        Synced   = 1,   // 已成功同步，取得 ErpVoucherNo
        Failed   = 2,   // 拋轉失敗（可重試）
        Excluded = 3    // 手動排除，不再拋轉
    }

    /// <summary>
    /// 需要拋轉至外部 ERP 的實體（§2.1, §5.4）。
    /// APInvoice、StockMovement 等財務/庫存單據實作此介面。
    /// </summary>
    public interface IErpSyncEntity
    {
        ErpSyncStatus ErpSyncStatus   { get; set; }
        string?       ErpVoucherNo    { get; set; }   // ERP 回寫的傳票號
        DateTime?     ErpSyncTime     { get; set; }   // 成功拋轉時間
        string?       ErpErrorMessage { get; set; }   // 最後一次失敗訊息
        int           ErpRetryCount   { get; set; }   // 累計重試次數
    }
}
