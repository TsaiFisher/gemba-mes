using Microsoft.EntityFrameworkCore;
using SmartFactory.MES.Data;
using SmartFactory.MES.Modules.BAS.Models;
using SmartFactory.MES.Modules.MFG.Models;

namespace SmartFactory.MES.Modules.MFG.Services
{
    /// <summary>
    /// 工作中心的超量報工容許率覆寫（WorkCenter.OverReportTolerancePct，2026-11-20）。
    /// 桌機報工、手機報工、領料額度三處共用，「這張派工適用幾 %」只有一個答案。
    /// </summary>
    public static class WorkCenterTolerance
    {
        public static async Task<decimal?> ForOperationAsync(
            ApplicationDbContext db, string workOrderId, int operationSeq, string? plantId, CancellationToken ct = default)
        {
            var wc = await db.WorkOrderOperations.AsNoTracking()
                .Where(o => o.WorkOrderId == workOrderId && o.OperationSeq == operationSeq)
                .Select(o => o.WorkCenterId).FirstOrDefaultAsync(ct);
            if (wc == null) return null;
            return await db.Set<WorkCenter>().IgnoreQueryFilters().AsNoTracking()
                .Where(w => w.WorkCenterCode == wc && w.PlantId == plantId)
                .Select(w => w.OverReportTolerancePct).FirstOrDefaultAsync(ct);
        }

        public static Task<decimal?> ForDispatchAsync(ApplicationDbContext db, Dispatch d, CancellationToken ct = default)
            => ForOperationAsync(db, d.WorkOrderId, d.OperationSeq, d.PlantId, ct);
    }
}
