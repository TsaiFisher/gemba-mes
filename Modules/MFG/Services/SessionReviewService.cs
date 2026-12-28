using Microsoft.EntityFrameworkCore;
using SmartFactory.MES.Data;
using SmartFactory.MES.Modules.BAS.Models;
using SmartFactory.MES.Modules.MFG.Models;
using SmartFactory.MES.Modules._Shared;

namespace SmartFactory.MES.Modules.MFG.Services
{
    /// <summary>
    /// 主管確認「忘記下工、系統自動收斂」的上工（2026-11-20，mfg-domain.md §16.3b）。
    ///
    /// <para>確認＝填入實際下工時間（預設推定時間）、轉為 Closed。時間改了的話，自動收斂時依推定時間
    /// 入帳的成本要跟著補差額：</para>
    /// <list type="bullet">
    /// <item>製造費用：一般機台＝時數差額 × 機台費率；生產線＝同派工上工區間「聯集」的差額 × 費率
    ///   （生產線製費依運轉時間窗，不隨人數疊加——與 ProductionCostAccrualService 一致）。</item>
    /// <item>人工：同一作業員在新舊時間範圍內的上工全部重新分攤（一人多機時，殭屍上工改短後，
    ///   重疊的其他上工分到的份額會變多），差額記回各工單。</item>
    /// </list>
    /// 月底實際費率重估會依最終的上工時間重新回刷，這裡的差額讓月中的工單成本也正確。
    /// </summary>
    public interface ISessionReviewService
    {
        /// <summary>確認；失敗回傳給畫面看的原因，成功回 null。呼叫端負責 SaveChanges。</summary>
        Task<string?> ConfirmAsync(string sessionId, DateTime actualEndUtc, string? remark, string reviewerId,
                                   DateTime nowUtc, CancellationToken ct = default);
    }

    public class SessionReviewService : ISessionReviewService
    {
        private readonly ApplicationDbContext _db;
        private readonly IProductionCostAccrualService _accrual;

        public SessionReviewService(ApplicationDbContext db, IProductionCostAccrualService accrual)
        {
            _db = db; _accrual = accrual;
        }

        public async Task<string?> ConfirmAsync(string sessionId, DateTime actualEndUtc, string? remark,
            string reviewerId, DateTime nowUtc, CancellationToken ct = default)
        {
            var s = await _db.ProductionSessions.FirstOrDefaultAsync(x => x.SessionId == sessionId, ct);
            if (s == null) return PzText.Get("Mfg_SessionNotFound");
            if (s.Status != ProductionSessionStatus.AutoClosed) return PzText.Get("Mfg_SessionNotPendingReview");
            if (actualEndUtc <= s.StartAt) return PzText.Get("Mfg_SessionEndBeforeStart");
            if (actualEndUtc > nowUtc) return PzText.Get("Mfg_SessionEndInFuture");

            var oldEnd = s.EndAt!.Value;
            s.EndAt        = actualEndUtc;
            s.Status       = ProductionSessionStatus.Closed;
            s.ReviewedAt   = nowUtc;
            s.ReviewedBy   = reviewerId;
            s.ReviewRemark = string.IsNullOrWhiteSpace(remark) ? null : remark.Trim();
            s.UpdatedAt    = nowUtc;

            if (actualEndUtc != oldEnd)
            {
                await AdjustOverheadAsync(s, oldEnd, actualEndUtc, ct);

                if (!string.IsNullOrEmpty(s.OperatorId))
                {
                    var from = s.StartAt;
                    var to   = oldEnd > actualEndUtc ? oldEnd : actualEndUtc;
                    await _accrual.ReallocateOperatorLaborAsync(s.OperatorId, from, to);
                }
                else
                {
                    // 沒有作業員的舊紀錄：人工直接依時數差額
                    var rate = await RatesAsync(s.DispatchId, ct);
                    var wo = await _db.WorkOrders.FirstOrDefaultAsync(w => w.WorkOrderId == s.WorkOrderId, ct);
                    if (rate is { } r && wo != null)
                    {
                        var delta = (decimal)(actualEndUtc - oldEnd).TotalHours;
                        s.LaborHours = Math.Round((s.LaborHours ?? (decimal)(oldEnd - s.StartAt).TotalHours) + delta, 4);
                        wo.ActualLaborCost += delta * r.Labor;
                    }
                }
            }
            return null;
        }

        private async Task AdjustOverheadAsync(ProductionSession s, DateTime oldEnd, DateTime newEnd, CancellationToken ct)
        {
            if (await RatesAsync(s.DispatchId, ct) is not { } r) return;
            var wo = await _db.WorkOrders.FirstOrDefaultAsync(w => w.WorkOrderId == s.WorkOrderId, ct);
            if (wo == null) return;

            decimal deltaHours;
            if (!r.IsLine)
            {
                deltaHours = (decimal)(newEnd - oldEnd).TotalHours;
            }
            else
            {
                var others = await _db.ProductionSessions.AsNoTracking()
                    .Where(x => x.DispatchId == s.DispatchId && x.SessionId != s.SessionId && x.EndAt != null)
                    .Select(x => new { x.StartAt, End = x.EndAt!.Value })
                    .ToListAsync(ct);
                var baseList = others.Select(o => (o.StartAt, o.End)).ToList();
                var before = SmartFactory.MES.Services.IntervalUnion.Hours(baseList.Append((s.StartAt, oldEnd)));
                var after  = SmartFactory.MES.Services.IntervalUnion.Hours(baseList.Append((s.StartAt, newEnd)));
                deltaHours = after - before;
            }
            wo.ActualOverheadCost += deltaHours * r.Machine;
            wo.UpdatedAt = DateTime.UtcNow;
        }

        private async Task<(decimal Labor, decimal Machine, bool IsLine)?> RatesAsync(string dispatchId, CancellationToken ct)
        {
            var d = await _db.Dispatches.AsNoTracking().FirstOrDefaultAsync(x => x.DispatchId == dispatchId, ct);
            if (d == null) return null;
            var wcCode = await _db.WorkOrderOperations.AsNoTracking()
                .Where(o => o.WorkOrderId == d.WorkOrderId && o.OperationSeq == d.OperationSeq)
                .Select(o => o.WorkCenterId).FirstOrDefaultAsync(ct);
            if (wcCode == null) return null;
            var wc = await _db.Set<WorkCenter>().AsNoTracking()
                .FirstOrDefaultAsync(w => w.WorkCenterCode == wcCode, ct);
            return wc == null ? null : (wc.StandardLaborCost, wc.MachineHourlyRate, wc.IsProductionLine);
        }
    }
}
