using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SmartFactory.MES.Data;
using SmartFactory.MES.Modules.RPT.Models;
using SmartFactory.MES.Modules.RPT.Services.Jobs;
using SmartFactory.MES.Services;
using SmartFactory.MES.Services.Ai;

namespace SmartFactory.MES.Modules.RPT.Services.AiUsage
{
    public interface IAiUsageReportService
    {
        Task<AiUsageReportVm> BuildAsync(string? period, string? host, DateTime utcNow, CancellationToken ct = default);

        /// <summary>
        /// 指定一位使用者在期間內的推論紀錄（B6 第 6 步、D7）。<b>只讀明細</b>（每日彙總不含使用者），
        /// 新的在前、最多 <see cref="AiUsageUserRecordsVm.MaxRows"/> 筆。
        /// <paramref name="userId"/> 空白時丟 <see cref="ArgumentException"/>——<b>沒有「全部使用者」這個選項</b>，
        /// 呼叫端（Controller）在這之前就要擋下並回 400。權限與稽核事件也在呼叫端，這裡只查資料。
        /// </summary>
        Task<AiUsageUserRecordsVm> UserRecordsAsync(string userId, string? period, DateTime utcNow, CancellationToken ct = default);

        /// <summary>指定使用者查詢的對象下拉：全部帳號（依帳號排序）。只在系統管理員看得到的區塊用到。</summary>
        Task<IReadOnlyList<AiUsageUserOption>> UserOptionsAsync(CancellationToken ct = default);
    }

    /// <summary>
    /// 「AI 用量」畫面的資料（B6 D6）。只讀，不寫任何東西；不依廠別過濾（推論主機是全公司共用的）。
    ///
    /// <para><b>兩種來源怎麼接</b>：明細的刪除以「日界」為單位、而且一律先彙總再刪（D5），所以任何一天的明細不是完整就是整天沒有。
    /// 於是逐日決定：那一天（在目前的篩選下）有明細就讀明細，沒有才讀每日彙總——兩邊不重疊，不會重複計算；
    /// 「根本沒有用量」的日子兩邊都沒有資料，結果一樣。不用「最早一筆明細」當分界：那分不出「已刪除」與「沒有用量」。
    /// 明細的部分用同一個 <see cref="InferenceUsageAggregator"/> 換算成彙總的形狀再合併，口徑（提問數、推論時間）與排程寫進去的一致。</para>
    /// </summary>
    public sealed class AiUsageReportService : IAiUsageReportService
    {
        /// <summary>問模型駐留位置的時限：它只是頁首的附帶資訊，不能拖慢整頁。</summary>
        internal static readonly TimeSpan ResidencyTimeout = TimeSpan.FromSeconds(3);

        private readonly ApplicationDbContext _db;
        private readonly IDateTimeService _clock;
        private readonly ISystemParamService _params;
        private readonly IConfiguration _configuration;
        private readonly IServiceProvider _services;
        private readonly ILogger<AiUsageReportService> _logger;

        public AiUsageReportService(ApplicationDbContext db, IDateTimeService clock, ISystemParamService sysParams,
            IConfiguration configuration, IServiceProvider services, ILogger<AiUsageReportService> logger)
        {
            _db = db;
            _clock = clock;
            _params = sysParams;
            _configuration = configuration;
            _services = services;
            _logger = logger;
        }

        public async Task<AiUsageReportVm> BuildAsync(string? period, string? host, DateTime utcNow, CancellationToken ct = default)
        {
            utcNow = DateTime.SpecifyKind(utcNow, DateTimeKind.Utc);
            var vm = new AiUsageReportVm
            {
                Period = AiUsagePeriods.Normalize(period),
                Host = string.IsNullOrWhiteSpace(host) ? null : host.Trim(),
                WindowEndUtc = utcNow,
                AiEnabled = QA.QAModule.IsEnabled(_configuration),
                DetailRetentionDays = InferenceUsageRollupJobService.ResolveDetailRetentionDays(_configuration),
            };

            var today = LocalDay(utcNow);
            var days = AiUsagePeriods.DaysOf(vm.Period);
            vm.WindowStartUtc = days is { } n ? DayStartUtc(today.AddDays(-(n - 1))) : utcNow.AddHours(-24);

            var detailQ = _db.InferenceUsageRecords.AsNoTracking()
                .Where(r => r.StartedAt >= vm.WindowStartUtc && r.StartedAt <= utcNow);
            var dailyQ = _db.InferenceUsageDailies.AsNoTracking().Where(d => false);
            if (days is not null)
            {
                var startDay = LocalDay(vm.WindowStartUtc);
                dailyQ = _db.InferenceUsageDailies.AsNoTracking().Where(d => d.Day >= startDay && d.Day <= today);
            }

            vm.Hosts = (await detailQ.Select(r => r.Host).Distinct().ToListAsync(ct))
                .Union(await dailyQ.Select(d => d.Host).Distinct().ToListAsync(ct))
                .Where(h => h.Length > 0).OrderBy(h => h, StringComparer.Ordinal).ToList();

            if (vm.Host is { } hs)
            {
                detailQ = detailQ.Where(r => r.Host == hs);
                dailyQ = dailyQ.Where(d => d.Host == hs);
            }

            var detail = await detailQ.ToListAsync(ct);

            // 逐日決定來源（見類別註解）：那一天有明細就用明細，沒有才用彙總——兩邊不重疊。
            var detailDays = detail.Select(r => LocalDay(r.StartedAt)).ToHashSet();
            var dailies = (await dailyQ.ToListAsync(ct)).Where(d => !detailDays.Contains(d.Day)).ToList();

            // 只有明細才算得出的區塊從「最後一個只剩彙總的日子」的隔天起算
            vm.DetailFromUtc = vm.WindowStartUtc;
            if (dailies.Count > 0)
            {
                var after = DayStartUtc(dailies.Max(d => d.Day).AddDays(1));
                if (after > vm.DetailFromUtc) vm.DetailFromUtc = after;
            }
            vm.DetailPartial = vm.DetailFromUtc > vm.WindowStartUtc;

            // ── 總覽與依功能／階段：彙總（較早的日子）＋明細換算成彙總的形狀 ──
            var combined = dailies
                .Concat(detail.GroupBy(r => LocalDay(r.StartedAt))
                    .SelectMany(g => InferenceUsageAggregator.Aggregate(g.Key, g.ToList(), utcNow)))
                .ToList();

            vm.Features = combined
                .GroupBy(d => (Feature: AiFeatureCatalog.Canonical(d.Feature), d.Stage))
                .Select(g => new AiUsageFeatureRow(
                    g.Key.Feature, g.Key.Stage,
                    g.Sum(d => d.Questions), g.Sum(d => d.Calls), g.Sum(d => d.IncompleteCalls),
                    g.Sum(d => d.InferenceMs), g.Sum(d => d.LoadMs), g.Sum(d => d.PromptTokens), g.Sum(d => d.EvalTokens),
                    CallsOf(g, InferenceOutcome.Completed), CallsOf(g, InferenceOutcome.Discarded),
                    CallsOf(g, InferenceOutcome.Busy),
                    CallsOf(g, InferenceOutcome.Failed) + CallsOf(g, InferenceOutcome.Timeout) + CallsOf(g, InferenceOutcome.Unavailable),
                    CallsOf(g, InferenceOutcome.Cancelled)))
                .OrderByDescending(x => x.InferenceMs).ThenBy(x => x.Feature, StringComparer.Ordinal)
                .ThenBy(x => x.Stage, StringComparer.Ordinal)
                .ToList();

            vm.Questions = vm.Features.Sum(x => x.Questions);
            vm.Calls = vm.Features.Sum(x => x.Calls);
            vm.InferenceMs = vm.Features.Sum(x => x.InferenceMs);
            vm.LoadMs = vm.Features.Sum(x => x.LoadMs);
            vm.Busy = vm.Features.Sum(x => x.Busy);
            vm.Discarded = vm.Features.Sum(x => x.Discarded);
            vm.Failed = vm.Features.Sum(x => x.Failed);
            vm.Cancelled = vm.Features.Sum(x => x.Cancelled);
            vm.IncompleteCalls = vm.Features.Sum(x => x.IncompleteCalls);

            // ── 只有明細才算得出的區塊 ──
            var interactive = detail.Where(r => r.Lane == InferenceUsageLane.Interactive).ToList();
            var waits = interactive.Where(r => r.WaitMs is not null).Select(r => r.WaitMs!.Value).ToList();
            vm.WaitP50Ms = AiUsageMetrics.Percentile(waits, 0.5);
            vm.WaitP90Ms = AiUsageMetrics.Percentile(waits, 0.9);
            var userWaits = AiUsageMetrics.UserWaitMs(interactive).ToList();
            vm.UserWaitP50Ms = AiUsageMetrics.Percentile(userWaits, 0.5);
            vm.UserWaitP90Ms = AiUsageMetrics.Percentile(userWaits, 0.9);

            vm.Occupancy = AiUsageMetrics.OccupancyGrid(detail, ToLocal, vm.DetailFromUtc, utcNow);
            vm.BusyByHour = AiUsageMetrics.BusyGrid(detail, ToLocal);
            vm.Speeds = AiUsageMetrics.ModelSpeed(detail, ToLocal);
            vm.Loads = AiUsageMetrics.ModelLoads(detail);
            vm.Concentration = AiUsageMetrics.Concentration(detail);

            // ── 頁首：容量提示（前一日、全部主機）與模型駐留位置 ──
            vm.Thresholds = await InferenceCapacityAdvisor.ResolveAsync(_params);
            vm.Capacity = await AssessDayAsync(_db, today.AddDays(-1), vm.Thresholds, ct);
            await FillResidencyAsync(vm, ct);

            return vm;
        }

        public async Task<AiUsageUserRecordsVm> UserRecordsAsync(string userId, string? period, DateTime utcNow,
            CancellationToken ct = default)
        {
            // 第二道防線：Controller 已擋空白；萬一日後有別的呼叫端漏擋，這裡寧可丟例外，也不能退化成「不過濾」。
            if (string.IsNullOrWhiteSpace(userId))
                throw new ArgumentException("A user must be specified; there is no \"all users\" option.", nameof(userId));

            utcNow = DateTime.SpecifyKind(utcNow, DateTimeKind.Utc);
            var vm = new AiUsageUserRecordsVm
            {
                UserId = userId,
                Period = AiUsagePeriods.Normalize(period),
                WindowEndUtc = utcNow,
                DetailRetentionDays = InferenceUsageRollupJobService.ResolveDetailRetentionDays(_configuration),
            };
            vm.WindowStartUtc = AiUsagePeriods.DaysOf(vm.Period) is { } n
                ? DayStartUtc(LocalDay(utcNow).AddDays(-(n - 1)))
                : utcNow.AddHours(-24);
            vm.UserName = await _db.Users.AsNoTracking().Where(u => u.Id == userId)
                .Select(u => u.UserName).FirstOrDefaultAsync(ct);

            var q = _db.InferenceUsageRecords.AsNoTracking()
                .Where(r => r.UserId == userId && r.StartedAt >= vm.WindowStartUtc && r.StartedAt <= utcNow);
            vm.Total = await q.CountAsync(ct);
            vm.Rows = (await q.OrderByDescending(r => r.StartedAt).ThenByDescending(r => r.Id)
                    .Take(AiUsageUserRecordsVm.MaxRows).ToListAsync(ct))
                .Select(r => new AiUsageUserRow(ToLocal(r.StartedAt), AiFeatureCatalog.Canonical(r.Feature), r.Stage,
                    r.Outcome, r.ErrorCategory, r.Lane == InferenceUsageLane.Interactive, r.WaitMs, r.SlotMs))
                .ToList();
            return vm;
        }

        public async Task<IReadOnlyList<AiUsageUserOption>> UserOptionsAsync(CancellationToken ct = default) =>
            (await _db.Users.AsNoTracking()
                .Select(u => new { u.Id, u.UserName })
                .ToListAsync(ct))
            .Select(u => new AiUsageUserOption(u.Id, u.UserName ?? u.Id))
            .OrderBy(u => u.UserName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        /// <summary>
        /// 評估指定一天（全部推論主機）。畫面頁首與每日彙總排程共用：兩邊讀同一天的明細、用同一份判定。
        /// 明細已過保留期的日子回 null（彙總沒有百分位數，算不出來）。
        /// </summary>
        public static async Task<CapacityAssessment?> AssessDayAsync(ApplicationDbContext db,
            DateOnly day, CapacityThresholds thresholds, CancellationToken ct)
        {
            var from = InferenceUsageDays.DayStartUtc(day);
            var to = InferenceUsageDays.DayStartUtc(day.AddDays(1));
            var rows = await db.InferenceUsageRecords.AsNoTracking()
                .Where(r => r.StartedAt >= from && r.StartedAt < to)
                .ToListAsync(ct);
            return rows.Count == 0 ? null : InferenceCapacityAdvisor.Evaluate(day, rows, thresholds);
        }

        private async Task FillResidencyAsync(AiUsageReportVm vm, CancellationToken ct)
        {
            var residency = _services.GetService<IInferenceResidency>();
            if (residency is null) return;   // 關燈部署：沒有推論服務可問，不是錯誤
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(ResidencyTimeout);
            try
            {
                vm.Residency = await residency.GetResidencyAsync(cts.Token);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // 頁首附帶資訊：問不到就標示「無法取得」，整頁照常顯示。服務狀態由健康檢查負責出聲。
                _logger.LogWarning(ex, "AI 用量：讀取模型駐留位置失敗");
                vm.Residency = Array.Empty<ModelResidency>();
                vm.ResidencyUnavailable = true;
            }
        }

        private static int CallsOf(IEnumerable<InferenceUsageDaily> rows, string outcome) =>
            rows.Where(d => d.Outcome == outcome).Sum(d => d.Calls);

        /// <summary>檢視者的當地時間：只用在熱圖與週別這類「給人看的時刻」。哪幾筆算同一天一律用 <see cref="InferenceUsageDays"/>。</summary>
        private DateTime ToLocal(DateTime utc) => _clock.ToLocalTime(DateTime.SpecifyKind(utc, DateTimeKind.Utc));

        private static DateOnly LocalDay(DateTime utc) => InferenceUsageDays.DayOf(utc);

        private static DateTime DayStartUtc(DateOnly day) => InferenceUsageDays.DayStartUtc(day);
    }
}
