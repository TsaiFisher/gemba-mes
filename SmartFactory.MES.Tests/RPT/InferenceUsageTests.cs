using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SmartFactory.MES.Models;
using SmartFactory.MES.Modules.QA.Services;
using SmartFactory.MES.Modules.RPT.Models;
using SmartFactory.MES.Modules.RPT.Services;
using SmartFactory.MES.Modules.RPT.Services.Jobs;
using SmartFactory.MES.Services.Ai;
using SmartFactory.MES.Services.Jobs;
using Xunit;

namespace SmartFactory.MES.Tests.RPT
{
    /// <summary>
    /// 推論用量（B6）不需要資料庫的守門：功能歸屬（D3）、不存內容與不分人（D2、§9 #3 結構測試）、
    /// 彙總口徑（D4、D5）、保留期設定（§9 #3）。寫入與排程走真 PostgreSQL 的部分在整合測試。
    /// </summary>
    public class InferenceUsageTests
    {
        private static InferenceUsageEntry Entry(string stage = InferenceStage.Chat) => new()
        {
            StartedAtUtc = new DateTime(2091, 3, 1, 2, 0, 0, DateTimeKind.Utc),
            Stage = stage,
            Lane = InferenceUsageLane.Interactive,
            Host = "http://ollama:11434",
            Model = "gemma4:latest",
            Outcome = InferenceOutcome.Completed,
        };

        private static HttpContext Request(string controller, string action, string? userId = "u-1")
        {
            var ctx = new DefaultHttpContext { TraceIdentifier = "0HN-trace:00000001" };
            if (userId is not null)
                ctx.User = new ClaimsPrincipal(new ClaimsIdentity(
                    new[] { new Claim(ClaimTypes.NameIdentifier, userId), new Claim(ClaimTypes.Name, "alice") }, "test"));
            ctx.SetEndpoint(new Endpoint(null,
                new EndpointMetadataCollection(new ControllerActionDescriptor { ControllerName = controller, ActionName = action }),
                $"{controller}.{action}"));
            return ctx;
        }

        // ── 功能歸屬（D3）────────────────────────────────────────────────────

        [Fact]
        public void 端點請求_歸到控制器與動作_使用者取主鍵_關聯鍵取請求識別()
        {
            var row = InferenceUsageRecorder.BuildRow(Entry(), Request("QaAssistant", "AskStream"));

            Assert.Equal("QaAssistant.AskStream", row.Feature);
            Assert.Equal("u-1", row.UserId);                    // Identity 主鍵，不是登入名稱
            Assert.Equal("0HN-trace:00000001", row.CorrelationKey);
            Assert.Equal(DateTimeKind.Utc, row.StartedAt.Kind);
        }

        [Fact]
        public void 背景範圍_優先於請求_不記使用者與廠別_關聯鍵是那次執行()
        {
            using var _ = InferenceUsageScope.BeginJob(DocIndexBackgroundService.UsageJobKey);

            var row = InferenceUsageRecorder.BuildRow(Entry(InferenceStage.IndexEmbed), Request("QaAssistant", "Ask"));

            Assert.Equal("Job.DocIndex", row.Feature);
            Assert.Null(row.UserId);
            Assert.Null(row.PlantId);
            Assert.Equal(InferenceUsageScope.CurrentCorrelation, row.CorrelationKey);
        }

        [Fact]
        public void 沒有請求也沒有背景範圍_記未歸屬()
        {
            var row = InferenceUsageRecorder.BuildRow(Entry(), null);

            Assert.Equal(InferenceUsageRecorder.UnattributedFeature, row.Feature);
            Assert.Null(row.UserId);
            Assert.Null(row.CorrelationKey);
        }

        [Fact]
        public void 未登入的請求_不記使用者()
        {
            var row = InferenceUsageRecorder.BuildRow(Entry(), Request("QaAssistant", "Ask", userId: null));

            Assert.Equal("QaAssistant.Ask", row.Feature);
            Assert.Null(row.UserId);
        }

        [Fact]
        public void 超長的代碼截到欄位長度_不因為寫不進去而整筆丟掉()
        {
            var e = Entry();
            e.Model = new string('m', 300);
            e.ErrorCategory = new string('c', 80);

            var row = InferenceUsageRecorder.BuildRow(e, null);

            Assert.Equal(100, row.Model!.Length);
            Assert.Equal(24, row.ErrorCategory!.Length);
        }

        [Fact]
        public async Task 索引建置背景服務_範圍內的推論歸到索引建置()
        {
            string? seen = null;
            var builder = new CapturingBuilder(() => seen = InferenceUsageScope.CurrentFeature);
            var services = new ServiceCollection().AddSingleton<IDocIndexBuilder>(builder).BuildServiceProvider();
            var service = new DocIndexBackgroundService(services.GetRequiredService<IServiceScopeFactory>(),
                new ConfigurationBuilder().Build(), NullLogger<DocIndexBackgroundService>.Instance);

            await service.StartAsync(CancellationToken.None);
            await service.ExecuteTask!;
            await service.StopAsync(CancellationToken.None);

            Assert.Equal("Job.DocIndex", seen);
            Assert.Null(InferenceUsageScope.CurrentFeature);
        }

        [Fact]
        public async Task 每日排程基底_工作執行期間歸到該排程的型別名稱()
        {
            var job = new ScopeProbeJob();

            await job.StartAsync(CancellationToken.None);
            var seen = await job.Seen.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await job.StopAsync(CancellationToken.None);

            Assert.Equal("Job." + nameof(ScopeProbeJob), seen);
        }

        private sealed class CapturingBuilder : IDocIndexBuilder
        {
            private readonly Action _onEmbed;
            public CapturingBuilder(Action onEmbed) => _onEmbed = onEmbed;
            public Task<DocIndexResult> RebuildAsync(CancellationToken ct = default) =>
                Task.FromResult(new DocIndexResult(1, 0, 0, 0, 0, 0));
            public Task<(int Embedded, int Pending)> EmbedPendingAsync(CancellationToken ct = default)
            {
                _onEmbed();
                return Task.FromResult((0, 0));
            }
        }

        private sealed class ScopeProbeJob : DailyJobServiceBase
        {
            public TaskCompletionSource<string?> Seen { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private int? _hour;
            protected override int RunAtHour => _hour ??= (JobNow().Hour + 12) % 24;   // 測試期間碰不到定時路徑
            protected override string JobName => "範圍探針";
            protected override ILogger JobLogger => NullLogger.Instance;
            protected override IConfiguration JobConfiguration { get; } = new ConfigurationBuilder().Build();
            protected override TimeSpan StartupDelay => TimeSpan.Zero;
            protected override Task ExecuteJobAsync(CancellationToken ct)
            {
                Seen.TrySetResult(InferenceUsageScope.CurrentFeature);
                return Task.CompletedTask;
            }
        }

        // ── 不存內容、不分人（結構測試）──────────────────────────────────────

        private static string[] StringColumns<T>() => typeof(T).GetProperties()
            .Where(p => p.PropertyType == typeof(string))
            .Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();

        [Fact]
        public void 明細的文字欄位只有白名單內的代碼類欄位_各有長度上限()
        {
            // 日後有人加「提問」「答案」欄位，這裡會紅（D2：只記數字、不記內容）。
            Assert.Equal(new[]
            {
                "CorrelationKey", "ErrorCategory", "Feature", "Host", "Lane", "Model", "Outcome", "PlantId", "Stage", "UserId",
            }, StringColumns<InferenceUsageRecord>());

            foreach (var p in typeof(InferenceUsageRecord).GetProperties().Where(p => p.PropertyType == typeof(string)))
            {
                var max = p.GetCustomAttributes(typeof(MaxLengthAttribute), false).Cast<MaxLengthAttribute>().SingleOrDefault();
                Assert.True(max is not null && max.Length <= 450, $"{p.Name} 沒有長度上限");
            }
        }

        [Fact]
        public void 每日彙總沒有使用者欄位_文字欄位只有白名單()
        {
            // 彙總要留三年；它不含使用者，個人層級的資料才會隨明細一起到期（§9 #3）。
            Assert.DoesNotContain(typeof(InferenceUsageDaily).GetProperties(),
                p => p.Name.Contains("User", StringComparison.OrdinalIgnoreCase) ||
                     p.Name.Contains("Correlation", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(new[] { "Feature", "Host", "Model", "Outcome", "PlantId", "Stage" }, StringColumns<InferenceUsageDaily>());
        }

        [Fact]
        public void 兩張表都不是廠別實體_推論主機是全公司共用的資源()
        {
            Assert.False(typeof(IPlantEntity).IsAssignableFrom(typeof(InferenceUsageRecord)));
            Assert.False(typeof(IPlantEntity).IsAssignableFrom(typeof(InferenceUsageDaily)));
        }

        // ── 彙總口徑（D4、D5）────────────────────────────────────────────────

        private static long _id;

        private static InferenceUsageRecord Row(string feature, string stage, string? correlation, int minute,
            string outcome = InferenceOutcome.Completed, string lane = InferenceUsageLane.Interactive, string? user = "u-1",
            int? load = null, int? prompt = null, int? eval = null, int? total = null, int? wait = 10, int? slot = 100,
            bool incomplete = false) => new()
        {
            Id = Interlocked.Increment(ref _id),
            StartedAt = new DateTime(2091, 3, 1, 2, minute, 0, DateTimeKind.Utc),
            PlantId = "P1", UserId = user, Feature = feature, Stage = stage, CorrelationKey = correlation, Lane = lane,
            Host = "http://ollama:11434", Model = "gemma4:latest", Outcome = outcome,
            LoadMs = load, PromptEvalMs = prompt, EvalMs = eval, ServerTotalMs = total, WaitMs = wait, SlotMs = slot,
            PromptTokens = 10, EvalTokens = 5, Incomplete = incomplete,
        };

        [Fact]
        public void 提問數以關聯鍵去重_記在該鍵最早那一筆所屬的列_跨列加總不會一題算兩題()
        {
            var day = new DateOnly(2091, 3, 1);
            var rows = new[]
            {
                Row("QaAssistant.AskStream", InferenceStage.QueryEmbed, "req-1", 0),
                Row("QaAssistant.AskStream", InferenceStage.ChatStream, "req-1", 1),
                Row("QaAssistant.AskStream", InferenceStage.QueryEmbed, "req-2", 2),
                Row("QaAssistant.AskStream", InferenceStage.ChatStream, "req-2", 3),
                Row("QaAssistant.AskData", InferenceStage.ToolSelect, "req-3", 4),
                Row("QaAssistant.AskData", InferenceStage.Chat, "req-3", 5),
                // 背景工作的關聯鍵是一次執行，不是提問
                Row("Job.DocIndex", InferenceStage.IndexEmbed, "run-1", 6, lane: InferenceUsageLane.Background, user: null),
                Row("Job.DocIndex", InferenceStage.IndexEmbed, "run-1", 7, lane: InferenceUsageLane.Background, user: null),
            };

            var daily = InferenceUsageAggregator.Aggregate(day, rows, DateTime.UtcNow);

            Assert.Equal(3, daily.Sum(d => d.Questions));
            Assert.Equal(8, daily.Sum(d => d.Calls));
            Assert.Equal(2, daily.Single(d => d.Stage == InferenceStage.QueryEmbed).Questions);
            Assert.Equal(0, daily.Single(d => d.Stage == InferenceStage.ChatStream).Questions);
            Assert.Equal(1, daily.Single(d => d.Stage == InferenceStage.ToolSelect).Questions);
            Assert.Equal(0, daily.Single(d => d.Feature == "Job.DocIndex").Questions);
            Assert.All(daily, d => Assert.Equal(day, d.Day));
        }

        [Fact]
        public void 推論時間不含模型載入_嵌入以總計減載入推得_沒有服務端數字就是零()
        {
            Assert.Equal(1600, InferenceUsageAggregator.InferenceMsOf(
                Row("f", InferenceStage.Chat, null, 0, load: 5700, prompt: 600, eval: 1000, total: 7300)));
            Assert.Equal(56, InferenceUsageAggregator.InferenceMsOf(
                Row("f", InferenceStage.QueryEmbed, null, 0, load: 138, total: 194)));
            Assert.Equal(0, InferenceUsageAggregator.InferenceMsOf(
                Row("f", InferenceStage.Chat, null, 0, outcome: InferenceOutcome.Busy, slot: null)));
        }

        [Fact]
        public void 彙總列依鍵分組_數字相加_等候與名額內牆鐘分開記()
        {
            var rows = new[]
            {
                Row("QaAssistant.Ask", InferenceStage.Chat, "a", 0, load: 300, prompt: 100, eval: 900, total: 1300, wait: 50, slot: 1400),
                Row("QaAssistant.Ask", InferenceStage.Chat, "b", 1, load: 5000, prompt: 100, eval: 900, total: 6000, wait: 0, slot: 6100),
                Row("QaAssistant.Ask", InferenceStage.Chat, "c", 2, outcome: InferenceOutcome.Cancelled, wait: 5, slot: 700, incomplete: true),
            };

            var daily = InferenceUsageAggregator.Aggregate(new DateOnly(2091, 3, 1), rows, DateTime.UtcNow);

            var done = daily.Single(d => d.Outcome == InferenceOutcome.Completed);
            Assert.Equal((2, 2000L, 5300L, 7300L, 50L, 7500L), (done.Calls, done.InferenceMs, done.LoadMs, done.ServerTotalMs, done.WaitMs, done.SlotMs));
            var cancelled = daily.Single(d => d.Outcome == InferenceOutcome.Cancelled);
            Assert.Equal((1, 1, 0L), (cancelled.Calls, cancelled.IncompleteCalls, cancelled.InferenceMs));
        }

        [Fact]
        public void 同樣的明細永遠得到同樣的彙總_補跑與每天跑的數字相同的前提()
        {
            var rows = Enumerable.Range(0, 20).Select(i =>
                Row(i % 2 == 0 ? "QaAssistant.Ask" : "QaAssistant.AskData", i % 3 == 0 ? InferenceStage.Chat : InferenceStage.QueryEmbed,
                    $"r{i / 2}", i, load: i, prompt: i * 2, eval: i * 3, total: i * 7)).ToList();
            var day = new DateOnly(2091, 3, 1);
            var at = new DateTime(2091, 3, 2, 0, 0, 0, DateTimeKind.Utc);

            var a = InferenceUsageAggregator.Aggregate(day, rows, at);
            var b = InferenceUsageAggregator.Aggregate(day, rows.AsEnumerable().Reverse().ToList(), at);

            Assert.Equal(System.Text.Json.JsonSerializer.Serialize(a), System.Text.Json.JsonSerializer.Serialize(b));
        }

        // ── 保留期設定（§9 #3）──────────────────────────────────────────────

        private sealed class ListLogger : ILogger
        {
            public List<string> Warnings { get; } = new();
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel level, EventId id, TState state, Exception? ex, Func<TState, Exception?, string> f)
            {
                if (level == LogLevel.Warning) Warnings.Add(f(state, ex));
            }
        }

        private static IConfiguration Cfg(string key, string? value) =>
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [key] = value }).Build();

        [Theory]
        [InlineData(null, 90, false)]
        [InlineData("90", 90, false)]
        [InlineData("30", 30, false)]
        [InlineData("3", 7, true)]          // 低於下限取界限並警告
        [InlineData("1000", 365, true)]     // 不提供永久保留：設得再大也只到 365
        [InlineData("0", 90, false)]        // 0 或負數退回預設——不是「永久保留」
        [InlineData("-1", 90, false)]
        public void 明細保留天數_限7到365_不提供永久保留(string? configured, int expected, bool warns)
        {
            var log = new ListLogger();

            var days = InferenceUsageRollupJobService.ResolveDetailRetentionDays(
                Cfg(InferenceUsageRollupJobService.DetailRetentionDaysKey, configured), log);

            Assert.Equal(expected, days);
            Assert.Equal(warns, log.Warnings.Count > 0);
        }

        [Theory]
        [InlineData(null, 3)]
        [InlineData("5", 5)]
        [InlineData("0", 3)]
        [InlineData("-2", 3)]
        public void 每日彙總保留年數_預設3年_可以調長(string? configured, int expected) =>
            Assert.Equal(expected, InferenceUsageRollupJobService.ResolveDailyRetentionYears(
                Cfg(InferenceUsageRollupJobService.DailyRetentionYearsKey, configured)));
    }
}
