using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using SmartFactory.MES.Data;
using SmartFactory.MES.Modules.RPT.Models;
using SmartFactory.MES.Services;
using SmartFactory.MES.Services.Jobs;

namespace SmartFactory.MES.Modules.RPT.Services.Jobs
{
    /// <summary>
    /// 推論用量的每日彙總與保留期（B6 D5、§9 #3）。每天依序做三件事：
    /// <list type="number">
    /// <item>把已結束、還沒彙總的日子彙總進 <see cref="InferenceUsageDaily"/>（不含使用者）；</item>
    /// <item>刪除超過保留期、<b>而且已經彙總過</b>的明細；</item>
    /// <item>刪除超過保留期的每日彙總。</item>
    /// </list>
    ///
    /// <para><b>一律先彙總再刪</b>：第 1 步任何一天失敗就擲例外、整輪停下，第 2 步不會執行——
    /// 停機多日後第一次執行也一樣，任何一天都不會在彙總之前被刪掉。</para>
    ///
    /// <para><b>日界</b>依系統的顯示時區切（<see cref="DateTimeService.FallbackTimeZoneId"/>），
    /// 經 <see cref="InferenceUsageDays"/> 與「AI 用量」畫面共用——畫面有登入者，不能各自經 <see cref="IDateTimeService"/> 換算。</para>
    ///
    /// <para>最後順帶評估<b>前一日</b>的容量（B6 D6，<see cref="AiUsage.InferenceCapacityAdvisor"/>）：超過門檻寫一行警告日誌，
    /// 讓維運的日誌監看看得到；畫面頁首用同一份判定。只提示、不擋，也不進 <c>DataAuditService</c>。</para>
    /// </summary>
    public sealed class InferenceUsageRollupJobService : DailyJobServiceBase
    {
        public const string DetailRetentionDaysKey = "AiUsage:DetailRetentionDays";
        public const string DailyRetentionYearsKey = "AiUsage:DailyRetentionYears";

        public const int DefaultDetailRetentionDays = 90;
        public const int MinDetailRetentionDays = 7;
        public const int MaxDetailRetentionDays = 365;
        public const int DefaultDailyRetentionYears = 3;

        /// <summary>每日觸發時刻（排程時區）；與現場遙測清理同為離峰的 04:00。</summary>
        internal const int RunAtHourValue = 4;

        private readonly IServiceScopeFactory _scopeFactory;
        private readonly IConfiguration _configuration;
        private readonly ILogger<InferenceUsageRollupJobService> _logger;

        public InferenceUsageRollupJobService(
            IServiceScopeFactory scopeFactory,
            IConfiguration configuration,
            ILogger<InferenceUsageRollupJobService> logger)
        {
            _scopeFactory = scopeFactory;
            _configuration = configuration;
            _logger = logger;
        }

        protected override int RunAtHour => RunAtHourValue;
        protected override string JobName => "推論用量每日彙總";
        protected override ILogger JobLogger => _logger;
        protected override IConfiguration JobConfiguration => _configuration;

        /// <summary>留執行紀錄（ScheduledJobRun）：「彙總到底跑過沒」要查得到，不能只靠日誌。</summary>
        protected override IServiceScopeFactory? JobScopeFactory => _scopeFactory;

        protected override async Task ExecuteJobAsync(CancellationToken ct) => await RunOnceAsync(DateTime.UtcNow, ct);

        /// <summary>
        /// 明細保留天數：預設 90，限 7–365。超出範圍取最接近的界限並記警告；0 或負數退回 90。
        /// **不提供永久保留**：個人層級的資料必須隨明細到期（§9 #3）。
        /// </summary>
        public static int ResolveDetailRetentionDays(IConfiguration configuration, ILogger? log = null)
        {
            var configured = configuration.GetValue<int?>(DetailRetentionDaysKey);
            if (configured is null or <= 0) return DefaultDetailRetentionDays;
            var clamped = Math.Clamp(configured.Value, MinDetailRetentionDays, MaxDetailRetentionDays);
            if (clamped != configured.Value)
                log?.LogWarning("{Key}={Value} 超出允許範圍 {Min}–{Max}，改用 {Clamped} 天（明細不提供永久保留）。",
                    DetailRetentionDaysKey, configured.Value, MinDetailRetentionDays, MaxDetailRetentionDays, clamped);
            return clamped;
        }

        /// <summary>每日彙總保留年數：預設 3，可以調長（彙總不含個人資料）；0 或負數退回 3。</summary>
        public static int ResolveDailyRetentionYears(IConfiguration configuration)
        {
            var configured = configuration.GetValue<int?>(DailyRetentionYearsKey);
            return configured is > 0 ? configured.Value : DefaultDailyRetentionYears;
        }

        /// <summary>結果摘要（測試與日誌用）。值型別：R5b 只掃 class，這不是表單欄位。</summary>
        public readonly record struct RollupResult(IReadOnlyList<DateOnly> AggregatedDays, int DetailDeleted, int DailyDeleted,
            AiUsage.CapacityAssessment? Capacity = null);

        /// <summary>執行一輪。<paramref name="utcNow"/> 決定「今天」——今天還沒結束，不彙總、也不刪。</summary>
        public async Task<RollupResult> RunOnceAsync(DateTime utcNow, CancellationToken ct)
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

            var today = InferenceUsageDays.DayOf(utcNow);
            var todayStartUtc = InferenceUsageDays.DayStartUtc(today);

            // ① 彙總。逐一找「有明細的日子」：每一輪只用一次走索引的 MIN 查詢跳到下一個有資料的日子，
            //    停機一年也不會空轉三百多天。
            var aggregated = new List<DateOnly>();
            var firstUtc = await db.InferenceUsageRecords.AsNoTracking()
                .Where(r => r.StartedAt < todayStartUtc)
                .MinAsync(r => (DateTime?)r.StartedAt, ct);

            if (firstUtc is { } first)
            {
                var firstDay = InferenceUsageDays.DayOf(first);
                var doneDays = (await db.InferenceUsageDailies.AsNoTracking()
                        .Where(d => d.Day >= firstDay && d.Day < today)
                        .Select(d => d.Day).Distinct().ToListAsync(ct))
                    .ToHashSet();
                // 已彙總過、而且比最後彙總日還早的日子不再重算；最後彙總日本身重算一次，
                // 接住跨午夜才結束、晚寫進來的那幾筆（紀錄在呼叫結束時才寫，開始時間卻在前一天）。
                DateOnly? lastDone = doneDays.Count == 0 ? null : doneDays.Max();

                DateTime? cursor = first;
                while (cursor is { } at)
                {
                    var day = InferenceUsageDays.DayOf(at);
                    var from = InferenceUsageDays.DayStartUtc(day);
                    var to = InferenceUsageDays.DayStartUtc(day.AddDays(1));

                    if (!(doneDays.Contains(day) && day < lastDone))
                    {
                        await RollupDayAsync(db, day, from, to, ct);
                        aggregated.Add(day);
                    }

                    cursor = await db.InferenceUsageRecords.AsNoTracking()
                        .Where(r => r.StartedAt >= to && r.StartedAt < todayStartUtc)
                        .MinAsync(r => (DateTime?)r.StartedAt, ct);
                }
            }

            // ② 刪除過期明細。今天以前的每一天都在 ① 彙總過了（① 失敗會擲例外，走不到這裡）。
            var retentionDays = ResolveDetailRetentionDays(_configuration, _logger);
            var detailCutoffUtc = InferenceUsageDays.DayStartUtc(today.AddDays(-retentionDays));
            var detailDeleted = await db.InferenceUsageRecords
                .Where(r => r.StartedAt < detailCutoffUtc && r.StartedAt < todayStartUtc)
                .ExecuteDeleteAsync(ct);

            // ③ 刪除過期彙總。
            var years = ResolveDailyRetentionYears(_configuration);
            var dailyCutoff = today.AddYears(-years);
            var dailyDeleted = await db.InferenceUsageDailies
                .Where(d => d.Day < dailyCutoff)
                .ExecuteDeleteAsync(ct);

            if (aggregated.Count > 0 || detailDeleted > 0 || dailyDeleted > 0)
                _logger.LogInformation(
                    "推論用量每日彙總：彙總 {Days} 天（{First}～{Last}），刪除明細 {Detail} 筆（保留 {RetentionDays} 天）、" +
                    "彙總 {Daily} 列（保留 {Years} 年）",
                    aggregated.Count, aggregated.Count > 0 ? aggregated[0] : null, aggregated.Count > 0 ? aggregated[^1] : null,
                    detailDeleted, retentionDays, dailyDeleted, years);

            // ④ 前一日的容量提示（只提示、不擋）。評估失敗不影響已完成的彙總與刪除。
            AiUsage.CapacityAssessment? capacity = null;
            try
            {
                var thresholds = await AiUsage.InferenceCapacityAdvisor.ResolveAsync(
                    scope.ServiceProvider.GetRequiredService<ISystemParamService>());
                capacity = await AiUsage.AiUsageReportService.AssessDayAsync(db, today.AddDays(-1), thresholds, ct);
                if (capacity is { Any: true } c)
                    _logger.LogWarning(
                        "AI 容量提示（{Day}）：名額不足={Shortage}（忙碌拒絕 {BusyPct:0.#}%／門檻 {BusyThreshold}%，" +
                        "使用者等待 P90 {WaitP90} ms／門檻 {WaitThreshold} 秒）；模型反覆載入={Reloading}" +
                        "（載入時間佔 {LoadPct:0.#}%／門檻 {LoadThreshold}%）。處理方式見使用手冊〈AI 用量〉。",
                        c.Day, c.SlotShortage, c.BusyPct, thresholds.BusyPct, c.WaitP90Ms, thresholds.WaitP90Seconds,
                        c.Reloading, c.LoadPct, thresholds.LoadPct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "AI 容量提示評估失敗（彙總與刪除已完成）");
            }

            return new RollupResult(aggregated, detailDeleted, dailyDeleted, capacity);
        }

        /// <summary>彙總一天：整天覆寫（先刪再寫，同一筆交易），重跑不會重複計算。</summary>
        private static async Task RollupDayAsync(ApplicationDbContext db, DateOnly day, DateTime fromUtc, DateTime toUtc,
                                                 CancellationToken ct)
        {
            var rows = await db.InferenceUsageRecords.AsNoTracking()
                .Where(r => r.StartedAt >= fromUtc && r.StartedAt < toUtc)
                .ToListAsync(ct);
            var daily = InferenceUsageAggregator.Aggregate(day, rows, DateTime.UtcNow);

            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await db.InferenceUsageDailies.Where(d => d.Day == day).ExecuteDeleteAsync(ct);
            foreach (var d in daily) await InsertDailyAsync(db, d, ct);
            await tx.CommitAsync(ct);
        }

        private static readonly string[] DailyColumns =
        {
            "Day", "PlantId", "Feature", "Stage", "Host", "Model", "Outcome", "Calls", "Questions", "IncompleteCalls",
            "WaitMs", "SlotMs", "LoadMs", "InferenceMs", "ServerTotalMs", "PromptTokens", "EvalTokens", "InputCount",
            "AggregatedAt",
        };

        private static readonly NpgsqlDbType[] DailyTypes =
        {
            NpgsqlDbType.Date, NpgsqlDbType.Varchar, NpgsqlDbType.Varchar, NpgsqlDbType.Varchar, NpgsqlDbType.Varchar,
            NpgsqlDbType.Varchar, NpgsqlDbType.Varchar, NpgsqlDbType.Integer, NpgsqlDbType.Integer, NpgsqlDbType.Integer,
            NpgsqlDbType.Bigint, NpgsqlDbType.Bigint, NpgsqlDbType.Bigint, NpgsqlDbType.Bigint, NpgsqlDbType.Bigint,
            NpgsqlDbType.Bigint, NpgsqlDbType.Bigint, NpgsqlDbType.Bigint, NpgsqlDbType.TimestampTz,
        };

        private static readonly string InsertDailySql =
            "INSERT INTO \"InferenceUsageDailies\" (" + string.Join(',', DailyColumns.Select(c => $"\"{c}\"")) + ") VALUES (" +
            string.Join(',', DailyColumns.Select((_, i) => $"@p{i}")) + ")";

        /// <summary>寫入同樣不經 SaveChanges（每天幾十列，經稽核攔截器就是每天幾十筆無意義的 AuditLog）。</summary>
        private static async Task InsertDailyAsync(ApplicationDbContext db, InferenceUsageDaily d, CancellationToken ct)
        {
            object?[] values =
            {
                d.Day, d.PlantId, d.Feature, d.Stage, d.Host, d.Model, d.Outcome, d.Calls, d.Questions, d.IncompleteCalls,
                d.WaitMs, d.SlotMs, d.LoadMs, d.InferenceMs, d.ServerTotalMs, d.PromptTokens, d.EvalTokens, d.InputCount,
                d.AggregatedAt,
            };
            var ps = values.Select((v, i) => new NpgsqlParameter($"p{i}", DailyTypes[i]) { Value = v ?? DBNull.Value }).ToArray();
            await db.Database.ExecuteSqlRawAsync(InsertDailySql, ps, ct);
        }
    }
}
