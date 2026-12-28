using System.ComponentModel.DataAnnotations;

namespace SmartFactory.MES.Modules.MFG.Models
{
    /// <summary>
    /// 交期試算畫面的表單（B3 第 3 步）。只繫結這一個型別；試算本身的輸入輸出（DeliveryWhatIfOptions 等）
    /// 是純函式的型別，不直接繫結（見 ConventionTests R5b 註解）。欄位名走 ProjectZValidationResource。
    /// </summary>
    public class DeliveryWhatIfFormVm
    {
        [Required, MaxLength(30)]
        public string BatchId { get; set; } = string.Empty;

        /// <summary>目標交期（當天結束前完工即達標）。</summary>
        [Required]
        public DateOnly? TargetDueDate { get; set; }

        public bool AllowOvertime { get; set; } = true;

        /// <summary>每台每天在工作日曆原有加班之上最多再加幾小時（§9 #5：試算者輸入）。</summary>
        [Range(typeof(decimal), "0.5", "12")]
        public decimal MaxOvertimeHoursPerDay { get; set; } = 2m;

        public bool AllowPriority { get; set; } = true;

        /// <summary>不越過優先序 ≤ 此值的批（0＝不保護）。</summary>
        [Range(0, 9999)]
        public int ProtectPriorityUpTo { get; set; }

        public bool AllowUnlock { get; set; } = true;

        /// <summary>目標批尚未開工的工序；填了天數的才參與試算委外。</summary>
        public List<DeliveryWhatIfOutsourceInput> Outsource { get; set; } = new();
    }

    /// <summary>試算委外的一列：工序與試算者輸入的工作天數（空白＝不試算這道工序）。</summary>
    public class DeliveryWhatIfOutsourceInput
    {
        [MaxLength(30)]
        public string WorkOrderId { get; set; } = string.Empty;

        public int OperationSeq { get; set; }

        /// <summary>顯示用（工序名稱與工作中心），不參與試算。</summary>
        [MaxLength(100)]
        public string? OperationLabel { get; set; }

        [Range(1, 365)]
        public int? Days { get; set; }
    }
}
