using Microsoft.EntityFrameworkCore;
using SmartFactory.MES.Data;
using SmartFactory.MES.Models;
using SmartFactory.MES.Modules.BAS.Models;
using SmartFactory.MES.Modules.BAS.Services;
using SmartFactory.MES.Modules.MFG.Models;
using SmartFactory.MES.Services;

namespace SmartFactory.MES.Modules.MFG.Services
{
    /// <summary>某一天的班別時段（ShiftGroupDay 的投影）。<c>readonly record struct</c>：見 <c>ParsedChunk</c> 對 R5b 的說明。</summary>
    public readonly record struct ShiftDayWindow(TimeOnly? WorkStart, TimeOnly? WorkEnd, decimal OvertimeHours);

    /// <summary>
    /// 忘記下工的上工自動收斂（2026-11-20，mfg-domain.md §16.3b）。
    ///
    /// <para><b>要擋的失敗</b>：作業員交班忘了按下工，上工一路開到月底，工時灌水要到結算成本時才被發現；
    /// 一人多機切分（LaborTimeAllocator）下，一筆開著的殭屍上工還會一直稀釋同一人其他上工分到的工時。</para>
    ///
    /// <para><b>規則</b>：推定下工＝該上工所屬班別的收班時間（工作中心的班別群組，沒有就用廠別預設群組；
    /// 含加班工時）；找不到班別時＝上工時刻＋<see cref="ProjectZSystemParamKeys.MfgSessionAssumedShiftHours"/>。
    /// 推定下工再過 <see cref="ProjectZSystemParamKeys.MfgSessionAutoCloseGraceHours"/> 仍開著，就以推定下工時間
    /// 關閉、標為 <see cref="ProductionSessionStatus.AutoClosed"/>、成本照推定時間入帳，等主管確認實際時間。</para>
    ///
    /// <para>背景執行：一律 IgnoreQueryFilters＋明確 PlantId（背景服務沒有使用者情境）。</para>
    /// </summary>
    public interface ISessionAutoCloseService
    {
        /// <summary>收斂該廠逾時未下工的上工，回傳本次收斂的筆數。呼叫端負責 SaveChanges。</summary>
        Task<int> RunForPlantAsync(Plant plant, DateTime nowUtc, CancellationToken ct = default);
    }

    public class SessionAutoCloseService : ISessionAutoCloseService
    {
        public const decimal DefaultGraceHours = 2m;
        public const decimal DefaultAssumedShiftHours = 8m;

        /// <summary>提早打卡的容許：班別 08:00 開始，07:00 上工仍算這一班。</summary>
        internal static readonly TimeSpan EarlyClockIn = TimeSpan.FromHours(4);

        private readonly ApplicationDbContext _db;
        private readonly IPlantParamService _params;
        private readonly IProductionCostAccrualService _accrual;

        public SessionAutoCloseService(ApplicationDbContext db, IPlantParamService plantParams,
                                       IProductionCostAccrualService accrual)
        {
            _db = db; _params = plantParams; _accrual = accrual;
        }

        public async Task<int> RunForPlantAsync(Plant plant, DateTime nowUtc, CancellationToken ct = default)
        {
            var grace = await HoursParamAsync(ProjectZSystemParamKeys.MfgSessionAutoCloseGraceHours, plant.Id, DefaultGraceHours, ct);
            if (grace <= 0) return 0;   // 明確設 0＝停用
            var assumed = await HoursParamAsync(ProjectZSystemParamKeys.MfgSessionAssumedShiftHours, plant.Id, DefaultAssumedShiftHours, ct);
            if (assumed <= 0) assumed = DefaultAssumedShiftHours;

            var graceSpan = TimeSpan.FromHours((double)grace);
            var earliestPossible = nowUtc - graceSpan;   // 推定下工最早也在上工之後，先用它縮小範圍
            var open = await _db.ProductionSessions.IgnoreQueryFilters()
                .Where(s => s.PlantId == plant.Id && s.Status == ProductionSessionStatus.Open && s.StartAt < earliestPossible)
                .ToListAsync(ct);
            if (open.Count == 0) return 0;

            var tz = ResolveTimeZone(plant);
            var days = await ShiftDaysAsync(plant.Id, open, ct);

            var closed = 0;
            foreach (var s in open)
            {
                var window = days.TryGetValue(s.SessionId, out var d) ? d : null;
                var presumed = PresumedClockOutUtc(s.StartAt, tz, window, assumed);
                if (nowUtc < presumed + graceSpan) continue;

                s.EndAt        = presumed;
                s.Status       = ProductionSessionStatus.AutoClosed;
                s.AutoClosedAt = nowUtc;
                s.UpdatedAt    = nowUtc;
                await _accrual.AccrueOnSessionStopAsync(s);
                closed++;
            }
            return closed;
        }

        /// <summary>
        /// 推定下工（UTC）。<paramref name="dayOf"/>：本地日期 → 該日的班別時段（1=週一…7=週日已轉換好）；
        /// null＝沒有班別資料。先看前一天的跨午夜班，再看當天。
        /// </summary>
        public static DateTime PresumedClockOutUtc(DateTime startUtc, TimeZoneInfo tz,
            Func<DateOnly, ShiftDayWindow?>? dayOf, decimal assumedHours)
        {
            var fallback = startUtc.AddHours((double)assumedHours);
            if (dayOf == null) return fallback;

            var localStart = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(startUtc, DateTimeKind.Utc), tz);
            var today = DateOnly.FromDateTime(localStart);
            foreach (var day in new[] { today.AddDays(-1), today })
            {
                if (dayOf(day) is not { WorkEnd: { } workEnd } w) continue;
                var date = day.ToDateTime(TimeOnly.MinValue);
                var begin = w.WorkStart is { } ws ? date + ws.ToTimeSpan() : date;
                var end = date + workEnd.ToTimeSpan();
                if (end <= begin) end = end.AddDays(1);              // 跨午夜
                end = end.AddHours((double)w.OvertimeHours);          // 排了加班就算到加班結束

                if (localStart >= begin - EarlyClockIn && localStart < end)
                {
                    var utc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(end, DateTimeKind.Unspecified), tz);
                    return utc > startUtc ? utc : fallback;
                }
            }
            return fallback;   // 班外上工（加班沒排、臨時趕工）：用推定時數
        }

        /// <summary>每筆上工 → 依其工作中心（或廠別預設）班別群組的「本地日期 → 班別時段」查詢函式。</summary>
        private async Task<Dictionary<string, Func<DateOnly, ShiftDayWindow?>>> ShiftDaysAsync(
            string plantId, List<ProductionSession> sessions, CancellationToken ct)
        {
            var dispatchIds = sessions.Select(s => s.DispatchId).Distinct().ToList();
            var dispatches = await _db.Dispatches.IgnoreQueryFilters().AsNoTracking()
                .Where(d => dispatchIds.Contains(d.DispatchId))
                .Select(d => new { d.DispatchId, d.WorkOrderId, d.OperationSeq })
                .ToListAsync(ct);
            var woIds = dispatches.Select(d => d.WorkOrderId).Distinct().ToList();
            var ops = await _db.WorkOrderOperations.IgnoreQueryFilters().AsNoTracking()
                .Where(o => woIds.Contains(o.WorkOrderId))
                .Select(o => new { o.WorkOrderId, o.OperationSeq, o.WorkCenterId })
                .ToListAsync(ct);
            var wcGroups = await _db.Set<WorkCenter>().IgnoreQueryFilters().AsNoTracking()
                .Where(w => w.PlantId == plantId)
                .Select(w => new { w.WorkCenterCode, w.ShiftGroupCode })
                .ToDictionaryAsync(w => w.WorkCenterCode, w => w.ShiftGroupCode, ct);
            var defaultGroup = await _db.Set<ShiftGroup>().IgnoreQueryFilters().AsNoTracking()
                .Where(g => g.PlantId == plantId && g.IsDefault && g.IsActive)
                .Select(g => g.GroupCode).FirstOrDefaultAsync(ct);
            var groupDays = await _db.Set<ShiftGroupDay>().AsNoTracking()
                .Select(d => new { d.GroupCode, d.DayOfWeek, d.WorkStart, d.WorkEnd, d.DailyOvertimeHours })
                .ToListAsync(ct);

            Func<DateOnly, ShiftDayWindow?>? ForGroup(string? group) => group == null ? null : day =>
            {
                var dow = day.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)day.DayOfWeek;   // 1=週一…7=週日
                var g = groupDays.FirstOrDefault(x => x.GroupCode == group && x.DayOfWeek == dow);
                return g == null ? null : new ShiftDayWindow(g.WorkStart, g.WorkEnd, g.DailyOvertimeHours);
            };

            var result = new Dictionary<string, Func<DateOnly, ShiftDayWindow?>>();
            foreach (var s in sessions)
            {
                var d = dispatches.FirstOrDefault(x => x.DispatchId == s.DispatchId);
                var wc = d == null ? null : ops.FirstOrDefault(o => o.WorkOrderId == d.WorkOrderId && o.OperationSeq == d.OperationSeq)?.WorkCenterId;
                var group = (wc != null && wcGroups.TryGetValue(wc, out var g) ? g : null) ?? defaultGroup;
                if (ForGroup(group) is { } f) result[s.SessionId] = f;
            }
            return result;
        }

        private async Task<decimal> HoursParamAsync(string key, string plantId, decimal fallback, CancellationToken ct)
        {
            var raw = (await _params.GetAsync(key, plantId, ct))?.Trim();
            if (string.IsNullOrEmpty(raw)) return fallback;
            return decimal.TryParse(raw, System.Globalization.NumberStyles.Number,
                       System.Globalization.CultureInfo.InvariantCulture, out var v) && v >= 0 ? v : fallback;
        }

        private static TimeZoneInfo ResolveTimeZone(Plant plant)
        {
            var id = string.IsNullOrWhiteSpace(plant.DefaultTimeZone) ? DateTimeService.FallbackTimeZoneId : plant.DefaultTimeZone;
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                return TimeZoneInfo.FindSystemTimeZoneById(DateTimeService.FallbackTimeZoneId);
            }
        }
    }
}
