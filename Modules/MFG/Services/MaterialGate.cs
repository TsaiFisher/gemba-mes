using Microsoft.EntityFrameworkCore;
using SmartFactory.MES.Data;
using SmartFactory.MES.Models;
using SmartFactory.MES.Modules.BAS.Services;
using SmartFactory.MES.Modules.MFG.Models;

namespace SmartFactory.MES.Modules.MFG.Services
{
    /// <summary>
    /// 開工物料備齊閘口（mfg-domain.md §21.5，廠別參數 <c>mfg_material_gate</c>：None／Warning／Block，預設 Warning）。
    ///
    /// <para>桌機與手機上工共用同一個判定。原本只有桌機 <c>DispatchController.StartSession</c> 檢查，
    /// 手機上工完全不看——廠別設成 Block，作業員改用手機照樣開工，Block 形同虛設。</para>
    ///
    /// <para>主管可在工單上「缺料放行」（<see cref="WorkOrder.MaterialGateOverrideReason"/>）：
    /// 該工單在 Block 下改以警示放行。放行記在工單而非開工當下，因為現場多半是作業員用自己的手機上工，
    /// 不可能讓主管在作業員的手機上登入覆寫。</para>
    ///
    /// 只在首次開工（派工尚未生產中）時檢查，續工不重複阻擋——由呼叫端判斷。
    /// 判定**唯讀**（<see cref="IWorkOrderMaterialReadinessService.EvaluateAsync"/>），不寫回工單的備齊狀態；
    /// 呼叫端要傳與自己同一個 <see cref="ApplicationDbContext"/> 的備齊服務，否則廠別過濾可能看不到工單。
    /// </summary>
    public static class MaterialGate
    {
        public const string GateNone    = "None";
        public const string GateWarning = "Warning";
        public const string GateBlock   = "Block";
        public const string DefaultGate = GateWarning;

        public static async Task<MaterialStartCheck> CheckStartAsync(
            ApplicationDbContext db, IPlantParamService plantParams, IWorkOrderMaterialReadinessService readiness,
            string? plantId, string workOrderId, CancellationToken ct = default)
        {
            var gate = (await plantParams.GetAsync(ProjectZSystemParamKeys.MfgMaterialGate, plantId, ct) ?? DefaultGate).Trim();
            if (string.Equals(gate, GateNone, StringComparison.OrdinalIgnoreCase))
                return MaterialStartCheck.Ok;

            var result = await readiness.EvaluateAsync(workOrderId, ct);
            if (result.Overall != MaterialReadinessStatus.Shortage)
                return MaterialStartCheck.Ok;

            if (!string.Equals(gate, GateBlock, StringComparison.OrdinalIgnoreCase))
                return new MaterialStartCheck(Blocked: false, Warned: true, Overridden: false);

            var overridden = await db.WorkOrders.AsNoTracking()
                .AnyAsync(w => w.WorkOrderId == workOrderId && w.MaterialGateOverrideReason != null, ct);
            return overridden
                ? new MaterialStartCheck(Blocked: false, Warned: true, Overridden: true)
                : new MaterialStartCheck(Blocked: true, Warned: false, Overridden: false);
        }

        /// <summary>工單在這些狀態才可以設定／撤銷缺料放行（已投產、尚未結束）。</summary>
        public static bool CanOverride(WorkOrder wo) =>
            wo.Status is WorkOrderStatus.Released or WorkOrderStatus.InProgress;
    }

    /// <summary>
    /// 開工前的物料檢查結果。Blocked／Warned 至多一個為 true；
    /// Overridden＝Block 下因主管缺料放行而改為警示。
    /// </summary>
    public readonly record struct MaterialStartCheck(bool Blocked, bool Warned, bool Overridden)
    {
        public static MaterialStartCheck Ok => new(false, false, false);
    }
}
