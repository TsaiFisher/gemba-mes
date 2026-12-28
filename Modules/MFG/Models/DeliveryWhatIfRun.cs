using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using SmartFactory.MES.Models;

namespace SmartFactory.MES.Modules.MFG.Models
{
    /// <summary>
    /// 交期試算紀錄（B3 D5，delivery-whatif-b3.md）：每次試算一列。用途是事後查「當時算給客戶的依據是什麼」：
    /// 目標批、交期、允許的槓桿與上限、基準與各方案、資料截至時刻與日曆指紋。
    ///
    /// <para>試算是登入使用者在畫面上做的，所以實作 <see cref="IPlantEntity"/>（全域廠別過濾適用）。
    /// 不實作資料權限：試算的輸入是全廠產能，紀錄依排程的讀取權限開放。</para>
    ///
    /// <para>保留 <see cref="RetentionDays"/> 天，每次寫入時順帶刪除本廠更舊的紀錄（與 <see cref="ScheduleRunLog"/> 同作法）。
    /// 規格 §5 原列三個系統參數（計算次數、秒數、保留天數），第 3 步改為常數，理由見規格 §10。</para>
    /// </summary>
    public class DeliveryWhatIfRun : IPlantEntity
    {
        /// <summary>紀錄保留天數。</summary>
        public const int RetentionDays = 90;

        [Key]
        public long RunId { get; set; }

        [MaxLength(20)]
        public string? PlantId { get; set; }

        [Required, MaxLength(30)]
        public string BatchId { get; set; } = string.Empty;

        /// <summary>目標交期（UTC；完工時刻不得晚於它）。</summary>
        public DateTime DueBy { get; set; }

        /// <summary>排序規則（<see cref="Services.ScheduleRule"/> 名稱，取本廠自動重排設定）。</summary>
        [Required, MaxLength(20)]
        public string Rule { get; set; } = string.Empty;

        /// <summary>凍結時界（小時，取本廠自動重排設定）；未設定為 null。</summary>
        [Column(TypeName = "decimal(18,4)")]
        public decimal? FreezeHours { get; set; }

        /// <summary>排程輸入的資料截至時刻（UTC，＝快照的 DataAsOf）。之後有異動＝紀錄過時。</summary>
        public DateTime DataAsOf { get; set; }

        /// <summary>排程視窗（日曆指紋的計算區間）。</summary>
        public DateOnly WindowFrom { get; set; }
        public DateOnly WindowTo { get; set; }

        /// <summary>工作日曆時段＋計劃停機的指紋（<see cref="Services.ScheduleFreshness.ComputeFingerprintAsync"/>）。</summary>
        public long CalendarFingerprint { get; set; }

        /// <summary>照目前排程的預估完工（UTC）；null＝有派工排不進。</summary>
        public DateTime? BaselineCompletion { get; set; }

        public bool BaselineMeetsDue { get; set; }

        /// <summary>基準與各方案中最早的預估完工（UTC）。</summary>
        public DateTime? BestCompletion { get; set; }

        /// <summary>有方案達到交期。</summary>
        public bool AnyPlanMeetsDue { get; set; }

        public int PlanCount { get; set; }

        /// <summary>規劃次數。</summary>
        public int Evaluations { get; set; }

        /// <summary>false＝計算預算用完，還有沒試的組合（畫面標「未窮舉」）。</summary>
        public bool Exhaustive { get; set; }

        public int ElapsedMs { get; set; }

        /// <summary>試算者勾選的槓桿與上限（<see cref="Services.DeliveryWhatIfOptions"/> 的 JSON）。</summary>
        [Required]
        public string OptionsJson { get; set; } = "{}";

        /// <summary>基準、各方案與代價（<see cref="Services.DeliveryWhatIfResult"/> 的 JSON）。</summary>
        [Required]
        public string ResultJson { get; set; } = "{}";

        /// <summary>試算者（使用者 ID）。</summary>
        [MaxLength(50)]
        public string? RunBy { get; set; }

        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    }
}
