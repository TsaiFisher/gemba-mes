using Microsoft.EntityFrameworkCore;
using SmartFactory.MES.Data;
using SmartFactory.MES.Modules.BAS.Models;
using SmartFactory.MES.Modules.MFG.Models;

namespace SmartFactory.MES.Modules.MFG.Services
{
    /// <inheritdoc cref="IProductionCostAccrualService" />
    public class ProductionCostAccrualService : IProductionCostAccrualService
    {
        private readonly ApplicationDbContext _db;

        public ProductionCostAccrualService(ApplicationDbContext db) => _db = db;

        public async Task AccrueOnSessionStopAsync(ProductionSession closedSession)
        {
            if (closedSession.EndAt == null) return;
            var hours = (decimal)(closedSession.EndAt.Value - closedSession.StartAt).TotalHours;
            if (hours <= 0) return;

            // IgnoreQueryFilters＋明確廠別：忘記下工自動收斂（SessionAutoCloseBackgroundService）在背景呼叫這裡，
            // 沒有使用者情境，廠別全域過濾會讓派工查不到而**靜默不入帳**（2026-11-20 實機驗證抓到：
            // 上工被收斂了、工單成本卻是 0；單元測試有設目前廠別，照不出來）。
            var dispatch = await _db.Dispatches.IgnoreQueryFilters()
                .FirstOrDefaultAsync(d => d.DispatchId == closedSession.DispatchId);
            if (dispatch == null) return;

            var op = await _db.WorkOrderOperations.IgnoreQueryFilters().AsNoTracking()
                .FirstOrDefaultAsync(o => o.WorkOrderId == dispatch.WorkOrderId && o.OperationSeq == dispatch.OperationSeq);
            if (op == null) return;

            var wc = await _db.Set<WorkCenter>().IgnoreQueryFilters().AsNoTracking()
                .FirstOrDefaultAsync(w => w.WorkCenterCode == op.WorkCenterId && w.PlantId == dispatch.PlantId);
            if (wc == null) return;

            var wo = await _db.WorkOrders.IgnoreQueryFilters().FirstOrDefaultAsync(w => w.WorkOrderId == dispatch.WorkOrderId);
            if (wo == null) return;

            // 人工成本：每人各自的工時，**扣掉同一人同時顧的其他上工**（一人多機，LaborTimeAllocator）。
            // 多人各做各的工時本來就該加總；同一個人同時開 4 張派工則不能算成 4 倍。
            var laborHours = await AllocatedLaborHoursAsync(closedSession);
            closedSession.LaborHours = Math.Round(laborHours, 4);
            wo.ActualLaborCost += laborHours * wc.StandardLaborCost;

            if (!wc.IsProductionLine)
            {
                // 一般機台恆同時只有 1 筆 Open session，session 工時＝機台占用時間，直接累加即可。
                wo.ActualOverheadCost += hours * wc.MachineHourlyRate;
            }
            else
            {
                // 生產線可能多人同時上工：overhead（機台/產線費用）不可按人頭疊加，否則 5 人同時
                // 上工 2 小時，overhead 會被灌成 10 小時份。改成「這張派工單最後一人下工」時，
                // 依「自上次結算後、本輪最早的上工時刻」到現在的運轉時間窗結算一次。
                // 以記憶體中的狀態判斷：同一批次關閉多筆（自動收斂、取消派工、報滿結案）時，其他筆在資料庫裡
                // 仍是 Open，直接 AnyAsync 會讓每一筆都以為還有人在線上，製費永遠不結算（2026-11-23 修正）。
                // 不加 AsNoTracking：已追蹤的實體會回傳記憶體裡的版本。
                var stillOpen = (await _db.ProductionSessions.IgnoreQueryFilters()
                        .Where(s => s.DispatchId == dispatch.DispatchId &&
                                    s.Status == ProductionSessionStatus.Open &&
                                    s.SessionId != closedSession.SessionId)
                        .ToListAsync())
                    .Any(s => s.Status == ProductionSessionStatus.Open);
                if (!stillOpen)
                {
                    var chargedThrough = dispatch.OverheadChargedThroughUtc ?? DateTime.MinValue;
                    var windowStart = await _db.ProductionSessions.IgnoreQueryFilters()
                        .Where(s => s.DispatchId == dispatch.DispatchId && s.StartAt > chargedThrough)
                        .MinAsync(s => (DateTime?)s.StartAt) ?? closedSession.StartAt;

                    var overheadHours = (decimal)(closedSession.EndAt.Value - windowStart).TotalHours;
                    if (overheadHours > 0)
                        wo.ActualOverheadCost += overheadHours * wc.MachineHourlyRate;

                    dispatch.OverheadChargedThroughUtc = closedSession.EndAt.Value;
                }
            }

            wo.UpdatedAt = DateTime.UtcNow;
        }

        public async Task<int> CloseOpenSessionsAsync(Dispatch dispatch, DateTime endAt)
        {
            var open = (await _db.ProductionSessions.IgnoreQueryFilters()
                    .Where(s => s.DispatchId == dispatch.DispatchId && s.Status == ProductionSessionStatus.Open)
                    .ToListAsync())
                .Where(s => s.Status == ProductionSessionStatus.Open)   // 記憶體中已關閉的（呼叫端自己那筆）跳過
                .OrderBy(s => s.StartAt)
                .ToList();
            var now = DateTime.UtcNow;
            foreach (var s in open)
            {
                s.EndAt     = endAt > s.StartAt ? endAt : s.StartAt;
                s.Status    = ProductionSessionStatus.Closed;
                s.UpdatedAt = now;
                await AccrueOnSessionStopAsync(s);
            }
            return open.Count;
        }

        public async Task<decimal> AllocatedLaborHoursAsync(ProductionSession session)
        {
            if (session.EndAt is not { } end || end <= session.StartAt) return 0m;
            var raw = (decimal)(end - session.StartAt).TotalHours;
            if (string.IsNullOrEmpty(session.OperatorId)) return raw;

            // 刻意不加 AsNoTracking：同一批次剛被關閉、還沒存檔的其他上工，EF 會回傳記憶體裡的版本
            // （EndAt 已有值）。IgnoreQueryFilters：背景排程（殭屍上工收斂）沒有使用者情境，
            // 廠別過濾會讓這裡撈到 0 筆；而同一個人同一時刻只會在一個地方，依作業員查就夠了。
            // 時間條件只用 StartAt 縮小範圍，EndAt 在記憶體裡判斷——資料庫裡的 EndAt 可能還是舊值。
            var others = await _db.ProductionSessions.IgnoreQueryFilters()
                .Where(s => s.OperatorId == session.OperatorId
                         && s.SessionId != session.SessionId
                         && s.StartAt < end)
                .ToListAsync();

            return LaborTimeAllocator.AllocatedHours(session.StartAt, end,
                others.Select(o => new WorkInterval(o.StartAt, o.EndAt)));
        }

        public async Task ReallocateOperatorLaborAsync(string operatorId, DateTime from, DateTime to)
        {
            // 某段上工的起訖被改了（殭屍上工審核改成實際下工時間），與它重疊的其他上工當初分到的份額就不對了。
            // 逐段重算，差額記回各自工單的實際人工成本。
            var affected = await _db.ProductionSessions.IgnoreQueryFilters()
                .Where(s => s.OperatorId == operatorId && s.EndAt != null
                         && s.StartAt < to && s.EndAt > from)
                .ToListAsync();

            foreach (var s in affected)
            {
                var newHours = Math.Round(await AllocatedLaborHoursAsync(s), 4);
                var oldHours = s.LaborHours ?? (decimal)(s.EndAt!.Value - s.StartAt).TotalHours;
                if (newHours == oldHours) continue;
                s.LaborHours = newHours;

                var rate = await LaborRateOfAsync(s.DispatchId);
                if (rate is null) continue;
                var wo = await _db.WorkOrders.IgnoreQueryFilters().FirstOrDefaultAsync(w => w.WorkOrderId == s.WorkOrderId);
                if (wo == null) continue;
                wo.ActualLaborCost += (newHours - oldHours) * rate.Value;
                wo.UpdatedAt = DateTime.UtcNow;
            }
        }

        private async Task<decimal?> LaborRateOfAsync(string dispatchId)
        {
            var d = await _db.Dispatches.IgnoreQueryFilters().AsNoTracking()
                .FirstOrDefaultAsync(x => x.DispatchId == dispatchId);
            if (d == null) return null;
            var wcCode = await _db.WorkOrderOperations.IgnoreQueryFilters().AsNoTracking()
                .Where(o => o.WorkOrderId == d.WorkOrderId && o.OperationSeq == d.OperationSeq)
                .Select(o => o.WorkCenterId).FirstOrDefaultAsync();
            if (wcCode == null) return null;
            return await _db.Set<WorkCenter>().IgnoreQueryFilters().AsNoTracking()
                .Where(w => w.WorkCenterCode == wcCode && w.PlantId == d.PlantId)
                .Select(w => (decimal?)w.StandardLaborCost).FirstOrDefaultAsync();
        }

        public async Task AccrueOnSetupDoneAsync(IReadOnlyList<ProductionSetup> closedSetups, Dispatch dispatch)
        {
            if (closedSetups.Count == 0) return;

            var op = await _db.WorkOrderOperations.AsNoTracking()
                .FirstOrDefaultAsync(o => o.WorkOrderId == dispatch.WorkOrderId
                                       && o.OperationSeq == dispatch.OperationSeq);
            if (op == null) return;

            var wc = await _db.Set<WorkCenter>().AsNoTracking()
                .FirstOrDefaultAsync(w => w.WorkCenterCode == op.WorkCenterId);
            if (wc == null) return;

            var wo = await _db.WorkOrders.FirstOrDefaultAsync(w => w.WorkOrderId == dispatch.WorkOrderId);
            if (wo == null) return;

            // 人工：逐人各自的備料時長加總。備料人員可能不是後面實際生產的人，
            // 這段工時要記在自己的頭上，才不會讓「換模的人」在成本上隱形。
            var laborHours = closedSetups
                .Where(s => s.SetupEndAt != null && s.SetupEndAt > s.SetupStartAt)
                .Sum(s => (decimal)(s.SetupEndAt!.Value - s.SetupStartAt).TotalHours);

            if (laborHours > 0)
                wo.ActualLaborCost += laborHours * wc.StandardLaborCost;

            // 製造費用：機台/產線在準備期間就占用一次，依時間窗結算，不隨人數疊加。
            var windowStart = closedSetups.Min(s => s.SetupStartAt);
            var windowEnd   = closedSetups.Max(s => s.SetupEndAt ?? s.SetupStartAt);
            var overheadHours = (decimal)(windowEnd - windowStart).TotalHours;
            if (overheadHours > 0)
                wo.ActualOverheadCost += overheadHours * wc.MachineHourlyRate;

            wo.UpdatedAt = DateTime.UtcNow;
        }
    }
}
