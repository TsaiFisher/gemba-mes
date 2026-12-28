using SmartFactory.MES.Modules.RPT.Models;
using SmartFactory.MES.Services;
using SmartFactory.MES.Services.Ai;

namespace SmartFactory.MES.Modules.RPT.Services.AiUsage
{
    /// <summary>一個模型一週的速度（token／秒的中位數）。值型別：唯讀渲染，沒有表單繫結。</summary>
    public readonly record struct ModelSpeedWeek(string Model, DateOnly WeekStart, double? PromptTps, double? EvalTps, int Samples);

    /// <summary>一個模型的載入次數與時間。</summary>
    public readonly record struct ModelLoadRow(string Model, int Calls, int Loads, long LoadMs);

    /// <summary>
    /// 集中度（§9 #2 裁決）：前 10% 使用者（至少 1 位）佔了多少。
    /// <b>結構上沒有任何使用者識別欄位</b>——只有人數與比例，測試以反射守住（不排名人，D7）。
    /// </summary>
    public readonly record struct ConcentrationResult(int Users, int TopUsers, decimal? BusyShare, decimal? InferenceShare);

    /// <summary>
    /// AI 用量畫面的計算（B6 D4、D6）。純函式：輸入明細列，輸出唯讀的統計；不碰資料庫、不讀時鐘。
    /// 時區換算由呼叫端以 <c>toLocal</c> 傳入（系統顯示時區，與每日彙總的日界同一個來源）。
    /// </summary>
    public static class AiUsageMetrics
    {
        /// <summary>
        /// 視為「真的載入了一次模型」的門檻。Ollama 即使模型已在記憶體裡，<c>load_duration</c> 也不是 0
        /// （2026-12-23 實測：常駐時 272 ms，冷啟動 5,697 ms），所以不能用「有沒有數字」判斷。
        /// </summary>
        public const int ReloadThresholdMs = 1000;

        /// <summary>集中度取前幾成的使用者。</summary>
        public const double TopUserFraction = 0.1;

        /// <summary>最近秩百分位數（P50＝中位數、P90）。沒有資料回 null。</summary>
        public static int? Percentile(IEnumerable<int> values, double p)
        {
            var sorted = values.OrderBy(v => v).ToArray();
            if (sorted.Length == 0) return null;
            var rank = (int)Math.Ceiling(p * sorted.Length);
            return sorted[Math.Clamp(rank - 1, 0, sorted.Length - 1)];
        }

        private static double? MedianOf(IEnumerable<double> values)
        {
            var sorted = values.OrderBy(v => v).ToArray();
            if (sorted.Length == 0) return null;
            var mid = sorted.Length / 2;
            return sorted.Length % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2;
        }

        /// <summary>
        /// 使用者實際等待的時間＝等候＋名額內牆鐘（D4 第 3 點）。只算互動車道、而且有等候數字的呼叫
        /// （被拒的那些也算：「時限內排不到」那種讓人等滿了時限）。
        /// <b>不是</b> <c>ServerTotalMs</c>：冷啟動時兩者可以差好幾秒，服務端數字看不到排隊。
        /// </summary>
        public static IEnumerable<int> UserWaitMs(IEnumerable<InferenceUsageRecord> rows) =>
            rows.Where(r => r.Lane == InferenceUsageLane.Interactive && r.WaitMs is not null)
                .Select(r => (int)Math.Min(int.MaxValue, (long)r.WaitMs!.Value + (r.SlotMs ?? 0)));

        /// <summary>
        /// 星期×小時的佔用率（0–1）。索引 [星期, 小時]，星期一＝0。
        ///
        /// <para>每台推論主機各自把名額區間（取得名額到完成）取聯集，切進每一個實際的小時，
        /// 取各主機中最高的那台（瓶頸）；同一格（例如「星期二 10 點」）在期間內出現好幾次，
        /// 以「被佔用的分鐘÷期間實際涵蓋的分鐘」平均。<b>不直接加總推論時間</b>：名額大於 1 時並行的呼叫會重複計算。</para>
        ///
        /// <para>期間完全沒涵蓋的格子回 null（例如 24 小時期間只涵蓋一天中的各小時一次、星期只有一兩天）。</para>
        /// </summary>
        public static double?[,] OccupancyGrid(
            IEnumerable<InferenceUsageRecord> rows, Func<DateTime, DateTime> toLocal,
            DateTime windowStartUtc, DateTime windowEndUtc)
        {
            var winS = toLocal(windowStartUtc);
            var winE = toLocal(windowEndUtc);

            // 每個實際的小時 → 各主機被佔用的分鐘
            var busyByHour = new Dictionary<DateTime, Dictionary<string, double>>();
            foreach (var host in rows.Where(r => r.SlotMs is > 0).GroupBy(r => r.Host))
            {
                var merged = IntervalUnion.Merge(host.Select(r =>
                {
                    var s = toLocal(r.StartedAt.AddMilliseconds(r.WaitMs ?? 0));
                    return (S: s, E: s.AddMilliseconds(r.SlotMs!.Value));
                }));
                foreach (var (s0, e0) in merged)
                {
                    var s = s0 < winS ? winS : s0;
                    var e = e0 > winE ? winE : e0;
                    for (var h = FloorHour(s); h < e; h = h.AddHours(1))
                    {
                        var from = s > h ? s : h;
                        var to = e < h.AddHours(1) ? e : h.AddHours(1);
                        if (to <= from) continue;
                        if (!busyByHour.TryGetValue(h, out var perHost)) busyByHour[h] = perHost = new();
                        perHost[host.Key] = perHost.GetValueOrDefault(host.Key) + (to - from).TotalMinutes;
                    }
                }
            }

            var covered = new double[7, 24];
            var occupied = new double[7, 24];
            for (var h = FloorHour(winS); h < winE; h = h.AddHours(1))
            {
                var from = winS > h ? winS : h;
                var to = winE < h.AddHours(1) ? winE : h.AddHours(1);
                if (to <= from) continue;
                var d = DayIndex(h.DayOfWeek);
                covered[d, h.Hour] += (to - from).TotalMinutes;
                if (busyByHour.TryGetValue(h, out var perHost)) occupied[d, h.Hour] += perHost.Values.Max();
            }

            var grid = new double?[7, 24];
            for (var d = 0; d < 7; d++)
                for (var hr = 0; hr < 24; hr++)
                    grid[d, hr] = covered[d, hr] > 0 ? Math.Min(1d, occupied[d, hr] / covered[d, hr]) : null;
            return grid;
        }

        /// <summary>忙碌拒絕的時段分布：[星期, 小時] 的次數，依呼叫開始的當地時間。</summary>
        public static int[,] BusyGrid(IEnumerable<InferenceUsageRecord> rows, Func<DateTime, DateTime> toLocal)
        {
            var grid = new int[7, 24];
            foreach (var r in rows.Where(r => r.Outcome == InferenceOutcome.Busy))
            {
                var t = toLocal(r.StartedAt);
                grid[DayIndex(t.DayOfWeek), t.Hour]++;
            }
            return grid;
        }

        /// <summary>
        /// 每個模型每週（星期一起算）讀提示與生成的速度中位數。只取兩個數字都有的呼叫——
        /// 嵌入沒有 <c>prompt_eval_duration</c>（§2.2 實測），自然不會混進來。
        /// </summary>
        public static List<ModelSpeedWeek> ModelSpeed(IEnumerable<InferenceUsageRecord> rows, Func<DateTime, DateTime> toLocal)
        {
            return rows
                .Where(r => !string.IsNullOrEmpty(r.Model) &&
                            ((r.PromptTokens is > 0 && r.PromptEvalMs is > 0) || (r.EvalTokens is > 0 && r.EvalMs is > 0)))
                .GroupBy(r => (Model: r.Model!, Week: WeekStart(DateOnly.FromDateTime(toLocal(r.StartedAt)))))
                .Select(g => new ModelSpeedWeek(
                    g.Key.Model, g.Key.Week,
                    MedianOf(g.Where(r => r.PromptTokens is > 0 && r.PromptEvalMs is > 0)
                              .Select(r => r.PromptTokens!.Value * 1000d / r.PromptEvalMs!.Value)),
                    MedianOf(g.Where(r => r.EvalTokens is > 0 && r.EvalMs is > 0)
                              .Select(r => r.EvalTokens!.Value * 1000d / r.EvalMs!.Value)),
                    g.Count()))
                .OrderBy(x => x.Model, StringComparer.Ordinal).ThenBy(x => x.WeekStart)
                .ToList();
        }

        /// <summary>每個模型的載入次數（<see cref="ReloadThresholdMs"/> 以上才算）與載入時間合計。</summary>
        public static List<ModelLoadRow> ModelLoads(IEnumerable<InferenceUsageRecord> rows) =>
            rows.Where(r => !string.IsNullOrEmpty(r.Model) && r.ServerTotalMs is not null)
                .GroupBy(r => r.Model!)
                .Select(g => new ModelLoadRow(g.Key, g.Count(),
                    g.Count(r => r.LoadMs >= ReloadThresholdMs), g.Sum(r => (long)(r.LoadMs ?? 0))))
                .OrderBy(x => x.Model, StringComparer.Ordinal)
                .ToList();

        /// <summary>
        /// 集中度：忙碌拒絕與推論時間中，前 10% 使用者（至少 1 位）所佔的比例。
        /// 只看有使用者的列（背景工作沒有人）。總數為 0 的那一項回 null。
        /// </summary>
        public static ConcentrationResult Concentration(IEnumerable<InferenceUsageRecord> rows)
        {
            var byUser = rows.Where(r => !string.IsNullOrEmpty(r.UserId))
                .GroupBy(r => r.UserId!)
                .Select(g => (Busy: (long)g.Count(r => r.Outcome == InferenceOutcome.Busy),
                              Inference: g.Sum(InferenceUsageAggregator.InferenceMsOf)))
                .ToList();
            var users = byUser.Count;
            if (users == 0) return new ConcentrationResult(0, 0, null, null);
            var top = Math.Max(1, (int)Math.Ceiling(users * TopUserFraction));
            return new ConcentrationResult(users, top,
                Share(byUser.Select(u => u.Busy), top), Share(byUser.Select(u => u.Inference), top));
        }

        private static decimal? Share(IEnumerable<long> perUser, int top)
        {
            var sorted = perUser.OrderByDescending(v => v).ToArray();
            var total = sorted.Sum();
            return total == 0 ? null : sorted.Take(top).Sum() * 100m / total;
        }

        /// <summary>星期一＝0 … 星期日＝6。</summary>
        public static int DayIndex(DayOfWeek d) => ((int)d + 6) % 7;

        private static DateOnly WeekStart(DateOnly day) => day.AddDays(-DayIndex(day.DayOfWeek));

        private static DateTime FloorHour(DateTime t) => new(t.Year, t.Month, t.Day, t.Hour, 0, 0, t.Kind);
    }
}
