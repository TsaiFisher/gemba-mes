using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using SmartFactory.MES.Models;

namespace SmartFactory.MES.Modules.MFG.Models
{
    /// <summary>上工紀錄狀態（mfg-domain.md §4.5）</summary>
    public enum ProductionSessionStatus
    {
        Open = 0,    // 已上工（StartAt 有值，EndAt 為空）
        Closed = 1,  // 已下工（EndAt 有值）
        /// <summary>
        /// 忘記下工、由系統在收班＋寬限期後自動收斂（2026-11-20）。EndAt＝推定下工時間，
        /// 成本已依推定時間入帳；待主管在「上工待確認」確認實際下工時間後轉為 <see cref="Closed"/>。
        /// 效率報表、等候時間建議值等要精確時間的地方在確認前不採用。
        /// </summary>
        AutoClosed = 2
    }

    /// <summary>
    /// 上工紀錄 — 誰、機台、模具、起訖時間（mfg-domain.md §4.5 / §5.3 / §16.3）。
    /// 一張派工可有多次上工（換班、中斷）。關閉時累計 WorkOrder.ActualLaborCost / ActualOverheadCost。
    /// </summary>
    public class ProductionSession : IPlantEntity
    {
        [Key, MaxLength(40)]
        public string SessionId { get; set; } = string.Empty;

        [Required, MaxLength(40)]
        public string DispatchId { get; set; } = string.Empty;

        /// <summary>冗餘存工單號，方便成本回寫查詢（避免 JOIN）</summary>
        [Required, MaxLength(40)]
        public string WorkOrderId { get; set; } = string.Empty;

        public ProductionSessionStatus Status { get; set; } = ProductionSessionStatus.Open;

        public DateTime StartAt { get; set; }

        public DateTime? EndAt { get; set; }

        /// <summary>操作員 ID</summary>
        [MaxLength(50)]
        public string? OperatorId { get; set; }

        /// <summary>
        /// 分攤後的人工小時數（下工時寫入，2026-11-20）。同一作業員同時開著多段上工時，
        /// 重疊的每一刻平均分給各段（<see cref="Services.LaborTimeAllocator"/>）；只有一段時等於 EndAt − StartAt。
        /// 平時入帳與月底實際費率重估都讀這一欄，兩邊的人工時數才會一致。
        /// <c>null</c>＝本欄位加入前關閉的舊紀錄，沿用 EndAt − StartAt。
        /// </summary>
        [Column(TypeName = "decimal(18,4)")]
        public decimal? LaborHours { get; set; }

        /// <summary>使用機台代碼（委外時為 null）</summary>
        [MaxLength(20)]
        public string? MachineCode { get; set; }

        /// <summary>使用模具代碼（可選）</summary>
        [MaxLength(30)]
        public string? ToolingCode { get; set; }

        /// <summary>系統自動收斂的時刻（<see cref="ProductionSessionStatus.AutoClosed"/>）；人工下工為 null。</summary>
        public DateTime? AutoClosedAt { get; set; }

        /// <summary>主管確認自動收斂上工的時刻與人員（確認後 Status 轉 Closed，這兩欄保留作稽核）。</summary>
        public DateTime? ReviewedAt { get; set; }

        [MaxLength(50)]
        public string? ReviewedBy { get; set; }

        /// <summary>確認時的說明（例如「交班時忘了按下工，實際 17:30 離開」）。</summary>
        [MaxLength(200)]
        public string? ReviewRemark { get; set; }

        public string? PlantId { get; set; }
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
        public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

        public Dispatch? Dispatch { get; set; }
        public ICollection<ProductionReport> Reports { get; set; } = new List<ProductionReport>();
    }
}
