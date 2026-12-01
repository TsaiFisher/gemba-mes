using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using SmartFactory.MES.Models;

namespace SmartFactory.MES.Modules.BAS.Models
{
    /// <summary>工作中心（WC）</summary>
    public class WorkCenter : IPlantEntity
    {
        [Key, MaxLength(20)]
        public string WorkCenterCode { get; set; } = string.Empty;

        [Required, MaxLength(100)]
        public string WorkCenterName { get; set; } = string.Empty;

        /// <summary>部門代號（從組織圖選取）</summary>
        [MaxLength(100)]
        public string? DepartmentId { get; set; }

        /// <summary>班制代號 → FK to ShiftGroup</summary>
        [MaxLength(20)]
        public string? ShiftGroupCode { get; set; }

        /// <summary>是否為生產線</summary>
        public bool IsProductionLine { get; set; }

        /// <summary>
        /// 允許一人多機（2026-11-20）：同一位作業員可同時在本工作中心與其他派工開著上工
        /// （CNC、沖壓、射出常見一人顧 3～5 台）。預設 false——開工時若該作業員另有未下工的上工，
        /// 只要任一方的工作中心不允許就擋下，也順便在「忘記下工就去別台開工」的當下攔住。
        /// 允許時人工時數依重疊時間平分（LaborTimeAllocator），不會重複計算。
        /// </summary>
        public bool AllowMultiMachineTending { get; set; }

        /// <summary>
        /// 超量報工容許率（%，2026-11-20）。<c>null</c>＝沿用廠別參數 mfg_over_report_tolerance_pct。
        /// 讓線材裁切、沖壓、化工分裝這類有自然尾數的產線單獨放寬，其餘產線維持嚴格。
        /// 領料額度也依同一個容許率放寬（多做的那幾 % 要有料）。
        /// </summary>
        [System.ComponentModel.DataAnnotations.Schema.Column(TypeName = "decimal(9,4)")]
        [System.ComponentModel.DataAnnotations.Range(0, 100)]
        public decimal? OverReportTolerancePct { get; set; }

        /// <summary>附加費率</summary>
        [Column(TypeName = "decimal(8,4)")]
        public decimal AdditionalRate { get; set; }

        /// <summary>標準工時單價（人工費率，元/小時；對應 mfg-domain.md §16.2 LaborHourlyRate）</summary>
        [Column(TypeName = "decimal(18,4)")]
        public decimal StandardLaborCost { get; set; }

        /// <summary>機台費率（元/小時），製造費用計算用（mfg-domain.md §16.2 MachineHourlyRate）</summary>
        [Column(TypeName = "decimal(18,4)")]
        public decimal MachineHourlyRate { get; set; }

        /// <summary>
        /// 預設備料倉：本工作中心的派工開備料單時，備料目標倉的預設值。
        /// 解析順序為「開單當下指定 &gt; 本欄位 &gt; 系統參數 mfg_default_staging_wh」，三層皆可覆寫。
        /// </summary>
        [MaxLength(20)]
        public string? StagingWhCode { get; set; }

        /// <summary>預設備料儲位（搭配 <see cref="StagingWhCode"/>；未填則由備料單開單時選擇）。</summary>
        [MaxLength(20)]
        public string? StagingLocationCode { get; set; }

        public bool IsActive { get; set; } = true;

        [MaxLength(500)]
        public string? Remarks { get; set; }

        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
        public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

        // IPlantEntity
        public string? PlantId { get; set; }

        // Navigation
        public ICollection<WorkCenterMachine> Machines { get; set; } = new List<WorkCenterMachine>();
    }
}
