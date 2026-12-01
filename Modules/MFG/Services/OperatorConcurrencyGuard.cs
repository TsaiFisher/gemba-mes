using Microsoft.EntityFrameworkCore;
using SmartFactory.MES.Data;
using SmartFactory.MES.Modules.BAS.Models;
using SmartFactory.MES.Modules.MFG.Models;
using SmartFactory.MES.Modules._Shared;

namespace SmartFactory.MES.Modules.MFG.Services
{
    /// <summary>開工前的一人多機檢查結果。<see cref="Message"/> 給畫面顯示。<c>readonly record struct</c>：見 <c>ParsedChunk</c> 對 R5b 的說明。</summary>
    public readonly record struct OperatorConcurrencyCheck(bool Allowed, string? Message = null);

    /// <summary>
    /// 一人多機開關（WorkCenter.AllowMultiMachineTending，2026-11-20）的開工檢查，手機與桌機共用。
    ///
    /// <para>作業員要在某張派工開工時，若他另有**未下工**的上工：本派工的工作中心與那些上工的工作中心
    /// 都允許一人多機才放行，任一方不允許就擋下，並說出是哪張派工還沒下工。
    /// 預設不允許，所以也在「A 台忘記下工就去 B 台開工」的當下就攔住——不必等收班後的殭屍上工收斂。</para>
    ///
    /// <para>IgnoreQueryFilters：同一個人同一時刻只在一個地方，跨廠別的未下工一樣算。</para>
    /// </summary>
    public static class OperatorConcurrencyGuard
    {
        public static async Task<OperatorConcurrencyCheck> CheckAsync(
            ApplicationDbContext db, string? operatorId, Dispatch target, CancellationToken ct = default)
        {
            if (string.IsNullOrEmpty(operatorId)) return new(true);

            var open = await db.ProductionSessions.IgnoreQueryFilters().AsNoTracking()
                .Where(s => s.OperatorId == operatorId
                         && s.Status == ProductionSessionStatus.Open
                         && s.DispatchId != target.DispatchId)
                .Select(s => s.DispatchId)
                .Distinct()
                .ToListAsync(ct);
            if (open.Count == 0) return new(true);

            var dispatches = await db.Dispatches.IgnoreQueryFilters().AsNoTracking()
                .Where(d => open.Contains(d.DispatchId) || d.DispatchId == target.DispatchId)
                .Select(d => new { d.DispatchId, d.WorkOrderId, d.OperationSeq, d.PlantId })
                .ToListAsync(ct);
            var woIds = dispatches.Select(d => d.WorkOrderId).Distinct().ToList();
            var ops = await db.WorkOrderOperations.IgnoreQueryFilters().AsNoTracking()
                .Where(o => woIds.Contains(o.WorkOrderId))
                .Select(o => new { o.WorkOrderId, o.OperationSeq, o.WorkCenterId })
                .ToListAsync(ct);
            var wcCodes = ops.Select(o => o.WorkCenterId).Distinct().ToList();
            var allow = await db.Set<WorkCenter>().IgnoreQueryFilters().AsNoTracking()
                .Where(w => wcCodes.Contains(w.WorkCenterCode))
                .Select(w => new { w.WorkCenterCode, w.PlantId, w.AllowMultiMachineTending })
                .ToListAsync(ct);

            bool Allows(string dispatchId)
            {
                var d = dispatches.FirstOrDefault(x => x.DispatchId == dispatchId);
                if (d == null) return false;
                var wc = ops.FirstOrDefault(o => o.WorkOrderId == d.WorkOrderId && o.OperationSeq == d.OperationSeq)?.WorkCenterId;
                // 查不到工作中心（委外工序、資料不全）＝不允許：寧可請人先下工，也不默默重複計工時
                return wc != null && allow.Any(w => w.WorkCenterCode == wc && w.PlantId == d.PlantId && w.AllowMultiMachineTending);
            }

            if (Allows(target.DispatchId) && open.All(Allows)) return new(true);

            return new(false, PzText.Get("Mfg_OperatorHasOpenSessionFmt", string.Join("、", open.OrderBy(x => x))));
        }
    }
}
