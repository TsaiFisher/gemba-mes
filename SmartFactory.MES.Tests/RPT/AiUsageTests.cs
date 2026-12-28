using System.Globalization;
using SmartFactory.MES.Modules._Shared;
using SmartFactory.MES.Modules.RPT.Controllers;
using SmartFactory.MES.Modules.RPT.Models;
using SmartFactory.MES.Modules.RPT.Services;
using SmartFactory.MES.Modules.RPT.Services.AiUsage;
using SmartFactory.MES.Services;
using SmartFactory.MES.Services.Ai;
using Xunit;

namespace SmartFactory.MES.Tests.RPT
{
    /// <summary>
    /// AI 用量畫面的計算（B6 §6「時間口徑」「集中度」「權限與個人查詢」中屬於純函式的部分）。
    /// 資料庫與畫面的部分在整合測試 <c>AiUsageIntegrationTests</c>。
    /// </summary>
    public class AiUsageTests
    {
        private static readonly DateTime T0 = new(2092, 3, 9, 2, 0, 0, DateTimeKind.Utc);   // 星期日；測試把 UTC 直接當「當地」

        // 測試一律以 UTC 當「當地」：熱圖的格子位置與時區無關，與時區有關的只有日界（另有專門的測試）
        private static DateTime Utc(DateTime t) => t;

        private static InferenceUsageRecord Row(
            DateTime startedAt, int? waitMs = 0, int? slotMs = null, string host = "h1",
            string lane = InferenceUsageLane.Interactive, string outcome = InferenceOutcome.Completed,
            string? category = null, string? user = null, string? model = "gemma4",
            int? load = null, int? promptMs = null, int? evalMs = null, int? total = null,
            int? promptTokens = null, int? evalTokens = null) => new()
        {
            StartedAt = startedAt, WaitMs = waitMs, SlotMs = slotMs, Host = host, Lane = lane,
            Outcome = outcome, ErrorCategory = category, UserId = user, Model = model,
            LoadMs = load, PromptEvalMs = promptMs, EvalMs = evalMs, ServerTotalMs = total,
            PromptTokens = promptTokens, EvalTokens = evalTokens, Feature = "QaAssistant.Ask", Stage = InferenceStage.Chat,
        };

        // ── 聯集（共用純函式）─────────────────────────────────────────────

        [Fact]
        public void 聯集_重疊只算一次_相鄰視為連續_空區間略過()
        {
            var h = (int n) => T0.AddHours(n);
            var merged = IntervalUnion.Merge(new[] { (h(5), h(6)), (h(0), h(2)), (h(1), h(3)), (h(3), h(4)), (h(7), h(7)) });

            Assert.Equal(new[] { (h(0), h(4)), (h(5), h(6)) }, merged);
            Assert.Equal(5m, IntervalUnion.Hours(merged));
        }

        // ── 佔用率熱圖 ─────────────────────────────────────────────────────

        [Fact]
        public void 佔用率_同主機兩筆名額區間重疊時不重複計算()
        {
            // 02:00 起 30 分鐘、02:15 起 30 分鐘 → 聯集 45 分鐘；直接加總會變成 60 分鐘（100%）
            var rows = new[]
            {
                Row(T0, waitMs: 0, slotMs: 30 * 60_000),
                Row(T0.AddMinutes(15), waitMs: 0, slotMs: 30 * 60_000),
            };
            var grid = AiUsageMetrics.OccupancyGrid(rows, Utc, T0, T0.AddHours(1));

            var d = AiUsageMetrics.DayIndex(T0.DayOfWeek);
            Assert.Equal(0.75, grid[d, T0.Hour]!.Value, 6);
        }

        [Fact]
        public void 佔用率_名額區間從等候結束才開始_跨小時正確切割()
        {
            // 02:50 開始排隊、等 10 分鐘，03:00 取得名額、佔 90 分鐘 → 3 點 100%、4 點 50%，2 點 0
            var start = T0.AddMinutes(50);
            var rows = new[] { Row(start, waitMs: 10 * 60_000, slotMs: 90 * 60_000) };
            var grid = AiUsageMetrics.OccupancyGrid(rows, Utc, T0, T0.AddHours(3));

            var d = AiUsageMetrics.DayIndex(T0.DayOfWeek);
            Assert.Equal(0d, grid[d, T0.Hour]);
            Assert.Equal(1d, grid[d, T0.Hour + 1]);
            Assert.Equal(0.5, grid[d, T0.Hour + 2]!.Value, 6);
            Assert.Null(grid[d, T0.Hour + 3]);   // 期間沒涵蓋
        }

        [Fact]
        public void 佔用率_多台主機取最忙的那台_不相加()
        {
            var rows = new[]
            {
                Row(T0, slotMs: 20 * 60_000, host: "a"),
                Row(T0, slotMs: 40 * 60_000, host: "b"),
            };
            var grid = AiUsageMetrics.OccupancyGrid(rows, Utc, T0, T0.AddHours(1));
            Assert.Equal(40d / 60, grid[AiUsageMetrics.DayIndex(T0.DayOfWeek), T0.Hour]!.Value, 6);
        }

        [Fact]
        public void 佔用率_同一格出現兩次時以期間涵蓋的分鐘平均()
        {
            // 兩個星期日的 2 點：第一週佔滿、第二週沒有 → 50%
            var rows = new[] { Row(T0, slotMs: 60 * 60_000) };
            var grid = AiUsageMetrics.OccupancyGrid(rows, Utc, T0, T0.AddDays(7).AddHours(1));
            Assert.Equal(0.5, grid[AiUsageMetrics.DayIndex(T0.DayOfWeek), T0.Hour]!.Value, 6);
        }

        [Fact]
        public void 忙碌分布_依呼叫開始的時段計數()
        {
            var rows = new[]
            {
                Row(T0, outcome: InferenceOutcome.Busy, category: InferenceBusyCategory.QueueFull),
                Row(T0.AddMinutes(5), outcome: InferenceOutcome.Busy, category: InferenceBusyCategory.NoSlotInTime),
                Row(T0.AddMinutes(6)),
            };
            var grid = AiUsageMetrics.BusyGrid(rows, Utc);
            Assert.Equal(2, grid[AiUsageMetrics.DayIndex(T0.DayOfWeek), T0.Hour]);
        }

        // ── 時間口徑 ───────────────────────────────────────────────────────

        [Fact]
        public void 使用者等待時間取應用端欄位_不等於服務端總計()
        {
            // 冷啟動：服務端只看到 7.3 秒，使用者卻先排了 20 秒隊——報表要顯示 27.4 秒，不是 7.3 秒
            var r = Row(T0, waitMs: 20_000, slotMs: 7_400, load: 5_700, total: 7_300);
            var wait = Assert.Single(AiUsageMetrics.UserWaitMs(new[] { r }));
            Assert.Equal(27_400, wait);
            Assert.NotEqual(r.ServerTotalMs, wait);
        }

        [Fact]
        public void 使用者等待時間只算互動車道()
        {
            var rows = new[] { Row(T0, waitMs: 1, slotMs: 1), Row(T0, waitMs: 9_000, slotMs: 9_000, lane: InferenceUsageLane.Background) };
            Assert.Equal(new[] { 2 }, AiUsageMetrics.UserWaitMs(rows));
        }

        [Theory]
        [InlineData(0.5, 5)]
        [InlineData(0.9, 9)]
        [InlineData(1.0, 10)]
        public void 百分位數_最近秩(double p, int expected) =>
            Assert.Equal(expected, AiUsageMetrics.Percentile(Enumerable.Range(1, 10).Reverse(), p));

        [Fact]
        public void 百分位數_沒有資料回null() => Assert.Null(AiUsageMetrics.Percentile(Array.Empty<int>(), 0.9));

        // ── 模型 ───────────────────────────────────────────────────────────

        [Fact]
        public void 模型速度_每週中位數_嵌入不列入()
        {
            var rows = new[]
            {
                Row(T0, promptMs: 1000, promptTokens: 100, evalMs: 1000, evalTokens: 10),
                Row(T0.AddHours(1), promptMs: 1000, promptTokens: 300, evalMs: 1000, evalTokens: 30),
                Row(T0.AddHours(2), promptMs: 1000, promptTokens: 200, evalMs: 1000, evalTokens: 20),
                Row(T0, model: "embed", promptTokens: 16, total: 50),   // 嵌入：沒有分段耗時
                Row(T0.AddDays(7), promptMs: 500, promptTokens: 100, evalMs: 500, evalTokens: 10),
            };
            var speed = AiUsageMetrics.ModelSpeed(rows, Utc);

            Assert.Equal(2, speed.Count);
            Assert.All(speed, s => Assert.Equal("gemma4", s.Model));
            Assert.Equal(new DateOnly(2092, 3, 3), speed[0].WeekStart);   // 3/9 是星期日 → 週一 3/3
            Assert.Equal((200d, 20d, 3), (speed[0].PromptTps, speed[0].EvalTps, speed[0].Samples));
            Assert.Equal((200d, 20d, 1), (speed[1].PromptTps, speed[1].EvalTps, speed[1].Samples));
        }

        [Fact]
        public void 模型載入_一秒以上才算一次()
        {
            var rows = new[]
            {
                Row(T0, load: 272, total: 3000),     // 常駐中的模型也會回報幾百毫秒
                Row(T0, load: 5697, total: 7353),
                Row(T0, load: null, total: null),    // 沒有服務端數字（被拒）不算呼叫
            };
            var load = Assert.Single(AiUsageMetrics.ModelLoads(rows));
            Assert.Equal(("gemma4", 2, 1, 5969L), (load.Model, load.Calls, load.Loads, load.LoadMs));
        }

        // ── 集中度（§9 #2）──────────────────────────────────────────────────

        [Fact]
        public void 集中度_使用者少於十位時至少取一位()
        {
            var rows = new[]
            {
                Row(T0, user: "u1", outcome: InferenceOutcome.Busy), Row(T0, user: "u1", outcome: InferenceOutcome.Busy),
                Row(T0, user: "u1", outcome: InferenceOutcome.Busy), Row(T0, user: "u2", outcome: InferenceOutcome.Busy),
                Row(T0, user: "u2", promptMs: 100, evalMs: 900), Row(T0, user: "u3", promptMs: 1000, evalMs: 2000),
                Row(T0, lane: InferenceUsageLane.Background, promptMs: 99_000, evalMs: 1),   // 沒有人的列不算
            };
            var c = AiUsageMetrics.Concentration(rows);

            Assert.Equal((3, 1), (c.Users, c.TopUsers));
            Assert.Equal(75m, c.BusyShare);             // u1：3／4
            Assert.Equal(75m, c.InferenceShare);        // u3：3000／4000
        }

        [Fact]
        public void 集中度_前百分之十向上取整()
        {
            var rows = Enumerable.Range(1, 11).Select(i => Row(T0, user: $"u{i}", promptMs: i, evalMs: 0)).ToArray();
            var c = AiUsageMetrics.Concentration(rows);
            Assert.Equal((11, 2), (c.Users, c.TopUsers));
            Assert.Equal((11m + 10m) * 100m / 66m, c.InferenceShare);
        }

        [Fact]
        public void 集中度_沒有拒絕時該項為null()
        {
            var c = AiUsageMetrics.Concentration(new[] { Row(T0, user: "u1", promptMs: 1, evalMs: 1) });
            Assert.Null(c.BusyShare);
        }

        /// <summary>不排名人（D7）：集中度、依功能的列、整個畫面的 VM 都不得有能放使用者識別的欄位。</summary>
        [Theory]
        [InlineData(typeof(ConcentrationResult))]
        [InlineData(typeof(AiUsageFeatureRow))]
        [InlineData(typeof(AiUsageReportVm))]
        [InlineData(typeof(ModelSpeedWeek))]
        [InlineData(typeof(ModelLoadRow))]
        [InlineData(typeof(CapacityAssessment))]
        public void 統計結構沒有使用者欄位(Type t)
        {
            var bad = t.GetProperties().Select(p => p.Name)
                .Where(n => n.Contains("User", StringComparison.OrdinalIgnoreCase) &&
                            n is not "Users" and not "TopUsers" and not "UserWaitP50Ms" and not "UserWaitP90Ms")
                .ToList();
            Assert.True(bad.Count == 0, $"{t.Name} 有使用者欄位：{string.Join(", ", bad)}");
            if (t == typeof(ConcentrationResult))
                Assert.DoesNotContain(t.GetProperties(), p => p.PropertyType == typeof(string));
        }

        // ── 容量提示 ───────────────────────────────────────────────────────

        private static IEnumerable<InferenceUsageRecord> Interactive(int completed, int busyQueueFull = 0, int busyUserInFlight = 0)
        {
            for (var i = 0; i < completed; i++) yield return Row(T0, waitMs: 100, slotMs: 1000, total: 900, load: 10);
            for (var i = 0; i < busyQueueFull; i++)
                yield return Row(T0, outcome: InferenceOutcome.Busy, category: InferenceBusyCategory.QueueFull, waitMs: 0);
            for (var i = 0; i < busyUserInFlight; i++)
                yield return Row(T0, outcome: InferenceOutcome.Busy, category: InferenceBusyCategory.UserInFlight, waitMs: 0);
        }

        [Fact]
        public void 容量_名額不足不計本人已有一則()
        {
            // 40 題完成、1 次排隊已滿、20 次「本人已有一則」：算進去會是 21／61＝34%，正確是 1／41＝2.4%
            var a = InferenceCapacityAdvisor.Evaluate(new DateOnly(2092, 3, 8),
                Interactive(40, busyQueueFull: 1, busyUserInFlight: 20), CapacityThresholds.Default);

            Assert.Equal((41, 1), (a.InteractiveCalls, a.BusyRejections));
            Assert.False(a.ShortageByBusy);
        }

        [Fact]
        public void 容量_忙碌比例超過門檻時提示()
        {
            var a = InferenceCapacityAdvisor.Evaluate(new DateOnly(2092, 3, 8), Interactive(30, busyQueueFull: 5), CapacityThresholds.Default);
            Assert.True(a.ShortageByBusy);
            Assert.True(a.SlotShortage);
        }

        [Fact]
        public void 容量_樣本太少不提示_門檻0不提示()
        {
            var few = InferenceCapacityAdvisor.Evaluate(default, Interactive(3, busyQueueFull: 3), CapacityThresholds.Default);
            Assert.False(few.Any);

            var off = InferenceCapacityAdvisor.Evaluate(default, Interactive(30, busyQueueFull: 30),
                CapacityThresholds.Default with { BusyPct = 0 });
            Assert.False(off.ShortageByBusy);
        }

        [Fact]
        public void 容量_使用者等待P90超過門檻()
        {
            var rows = Enumerable.Range(0, 30).Select(i => Row(T0, waitMs: i < 3 ? 10_000 : 100, slotMs: 70_000)).ToList();
            var a = InferenceCapacityAdvisor.Evaluate(default, rows, CapacityThresholds.Default);
            Assert.True(a.ShortageByWait);
            Assert.Equal(70_100, a.WaitP90Ms);
        }

        [Fact]
        public void 容量_模型反覆載入看載入時間佔服務端總時間()
        {
            var cold = Enumerable.Range(0, 25).Select(_ => Row(T0, load: 5_700, total: 7_300)).ToList();
            var warm = Enumerable.Range(0, 25).Select(_ => Row(T0, load: 272, total: 7_300)).ToList();
            Assert.True(InferenceCapacityAdvisor.Evaluate(default, cold, CapacityThresholds.Default).Reloading);
            Assert.False(InferenceCapacityAdvisor.Evaluate(default, warm, CapacityThresholds.Default).Reloading);
        }

        [Theory]
        [InlineData(null, null)]
        [InlineData("", null)]
        [InlineData("abc", null)]
        [InlineData("-1", null)]
        [InlineData("0", "0")]
        [InlineData(" 12.5 ", "12.5")]
        public void 容量門檻_非負數字才採用(string? raw, string? expected) =>
            Assert.Equal(expected is null ? null : decimal.Parse(expected, CultureInfo.InvariantCulture),
                InferenceCapacityAdvisor.ParseNonNegative(raw));

        // ── 功能對照表 ─────────────────────────────────────────────────────

        [Fact]
        public void 功能對照_別名收斂成正式鍵_未登錄原樣()
        {
            Assert.Equal("QaAssistant.Ask", AiFeatureCatalog.Canonical("QaAssistant.Ask"));
            Assert.Equal("Foo.Bar", AiFeatureCatalog.Canonical("Foo.Bar"));
            Assert.Null(AiFeatureCatalog.Find("Foo.Bar"));
            Assert.Equal("Foo.Bar", AiFeatureCatalog.DisplayName("Foo.Bar"));
        }

        [Fact]
        public void 功能對照_鍵與別名不重複_每個名稱都有中英文()
        {
            var keys = AiFeatureCatalog.Entries.SelectMany(e => e.Aliases.Prepend(e.Key)).ToList();
            Assert.Equal(keys.Count, keys.Distinct().Count());

            foreach (var culture in new[] { "zh-TW", "en-US" })
            {
                var prev = CultureInfo.CurrentUICulture;
                CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
                try
                {
                    foreach (var e in AiFeatureCatalog.Entries)
                        Assert.NotEqual(e.ResourceKey, AiFeatureCatalog.DisplayName(e.Key));
                    foreach (var stage in new[] { InferenceStage.ToolSelect, InferenceStage.Chat, InferenceStage.ChatStream,
                                                  InferenceStage.QueryEmbed, InferenceStage.IndexEmbed })
                        Assert.NotEqual(stage, AiUsageController.StageName(stage));
                }
                finally { CultureInfo.CurrentUICulture = prev; }
            }
        }

        // ── 匯出 ───────────────────────────────────────────────────────────

        [Fact]
        public void 匯出只有彙總_欄數一致_不含使用者()
        {
            var vm = new AiUsageReportVm
            {
                Features = new[]
                {
                    new AiUsageFeatureRow("QaAssistant.Ask", InferenceStage.Chat, 3, 4, 1, 12_340, 5_000, 800, 60, 2, 0, 1, 0, 1),
                },
            };
            var req = AiUsageController.BuildExport(vm);
            var row = Assert.Single(req.Rows);

            Assert.Equal(req.Headers.Length, row.Length);
            Assert.Equal(12.3m, row[4]);   // 推論時間以秒、一位小數
            Assert.DoesNotContain(req.Headers, h => h.Contains("User", StringComparison.OrdinalIgnoreCase) || h.Contains("使用者"));
        }

        // ── 期間與日界 ─────────────────────────────────────────────────────

        [Theory]
        [InlineData("24h", null)]
        [InlineData("7d", 7)]
        [InlineData("90d", 90)]
        [InlineData("365d", 7)]   // 不認得的收斂成預設，不擲例外
        [InlineData(null, 7)]
        public void 期間_不認得的收斂成預設(string? period, int? days) =>
            Assert.Equal(days, AiUsagePeriods.DaysOf(AiUsagePeriods.Normalize(period)));

        [Fact]
        public void 日界_依系統時區切_不依登入者()
        {
            // 台北 3/9 00:00 ＝ UTC 3/8 16:00：前一秒屬於 3/8、這一秒屬於 3/9
            var midnight = new DateTime(2092, 3, 8, 16, 0, 0, DateTimeKind.Utc);
            Assert.Equal(new DateOnly(2092, 3, 8), InferenceUsageDays.DayOf(midnight.AddSeconds(-1)));
            Assert.Equal(new DateOnly(2092, 3, 9), InferenceUsageDays.DayOf(midnight));
            Assert.Equal(midnight, InferenceUsageDays.DayStartUtc(new DateOnly(2092, 3, 9)));
            Assert.Equal(DateTimeKind.Utc, InferenceUsageDays.DayStartUtc(new DateOnly(2092, 3, 9)).Kind);
        }

        // ── 指定使用者查詢（第 6 步、D7）──────────────────────────────────────

        [Fact]
        public void 指定使用者_使用者等待與畫面同口徑_只算互動通道()
        {
            var interactive = new AiUsageUserRow(T0, "QaAssistant.Ask", InferenceStage.Chat, InferenceOutcome.Completed,
                null, Interactive: true, WaitMs: 200, SlotMs: 1500);
            Assert.Equal(1700, interactive.UserWaitMs);
            Assert.Equal(200, (interactive with { SlotMs = null }).UserWaitMs);      // 被擋下、沒拿到名額
            Assert.Null((interactive with { WaitMs = null }).UserWaitMs);
            Assert.Null((interactive with { Interactive = false }).UserWaitMs);      // 背景通道沒有人在等
        }

        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData(null)]
        public async Task 指定使用者_服務端空白使用者擲例外_不退化成全部使用者(string? userId)
        {
            // 第二道防線：Controller 先擋；服務本身也不接受空白。擲例外在碰資料庫之前，依賴給 null 即可
            var svc = new AiUsageReportService(null!, null!, null!, null!, null!, null!);
            await Assert.ThrowsAsync<ArgumentException>(() => svc.UserRecordsAsync(userId!, "7d", T0));
        }

        [Fact]
        public void 指定使用者_稽核事件記查詢者對象與期間()
        {
            var vm = new AiUsageUserRecordsVm
            {
                UserId = "u-target", UserName = "target01", Period = "30d", Total = 42,
                WindowStartUtc = new DateTime(2092, 2, 8, 16, 0, 0, DateTimeKind.Utc), WindowEndUtc = T0,
            };
            var log = AiUsageController.BuildUserQueryAudit("u-admin", "admin", vm, "P1", "10.0.0.9", "UA/1");

            Assert.Contains(log.Action, SmartFactory.MES.Models.AuditAction.All);   // 篩選下拉選得到、badge 顯示得出來
            Assert.Equal(AiUsageController.UserQueryAuditEntityType, log.EntityType);
            Assert.Equal("u-target", log.EntityId);
            Assert.Equal("u-admin", log.UserId);
            Assert.Equal("admin", log.UserName);
            Assert.Equal("P1", log.PlantId);
            Assert.Equal("10.0.0.9", log.IpAddress);
            Assert.Equal("UA/1", log.UserAgent);

            using var doc = System.Text.Json.JsonDocument.Parse(log.Changes!);
            var c = doc.RootElement;
            Assert.Equal("u-target", c.GetProperty("TargetUserId").GetString());
            Assert.Equal("target01", c.GetProperty("TargetUserName").GetString());
            Assert.Equal("30d", c.GetProperty("Period").GetString());
            Assert.Equal("2092-02-08T16:00:00.0000000Z", c.GetProperty("FromUtc").GetString());
            Assert.Equal("2092-03-09T02:00:00.0000000Z", c.GetProperty("ToUtc").GetString());
            Assert.Equal(42, c.GetProperty("Records").GetInt32());
            Assert.False(string.IsNullOrWhiteSpace(c.GetProperty("Remark").GetString()));
        }

        [Fact]
        public void 指定使用者_結果名稱與稽核類型都有中英文()
        {
            var shared = new System.Resources.ResourceManager("SmartFactory.MES.Resources.ProjectZSharedResource",
                typeof(SmartFactory.MES.ProjectZSharedResource).Assembly);
            foreach (var culture in new[] { "zh-TW", "en-US" })
            {
                var ci = CultureInfo.GetCultureInfo(culture);
                Assert.False(string.IsNullOrEmpty(shared.GetString("AuditEntity_" + AiUsageController.UserQueryAuditEntityType, ci)),
                    $"{culture} 缺少稽核類型名稱");

                var prev = CultureInfo.CurrentUICulture;
                CultureInfo.CurrentUICulture = ci;
                try
                {
                    // 英文名稱可能與代碼相同（Completed），所以看資源鍵有沒有譯文，不比對代碼
                    foreach (var outcome in InferenceOutcome.All)
                        Assert.NotEqual("AiOutcome_" + outcome, PzText.Get("AiOutcome_" + outcome));
                    Assert.Equal(PzText.Get("AiOutcome_" + InferenceOutcome.Busy), AiUsageController.OutcomeName(InferenceOutcome.Busy));
                    Assert.Equal("Whatever", AiUsageController.OutcomeName("Whatever"));   // 不認得的原樣顯示
                }
                finally { CultureInfo.CurrentUICulture = prev; }
            }
        }
    }
}
