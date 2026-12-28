using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using SmartFactory.MES.Data;
using SmartFactory.MES.IntegrationTests.MFG;
using SmartFactory.MES.Modules.QA.Services;
using SmartFactory.MES.Modules.RPT.Models;
using SmartFactory.MES.Modules.RPT.Services;
using SmartFactory.MES.Modules.RPT.Services.Jobs;
using SmartFactory.MES.Services.Ai;
using Xunit;

namespace SmartFactory.MES.IntegrationTests.RPT
{
    /// <summary>
    /// 推論用量（B6）走真 PostgreSQL：參數化 INSERT（整欄 NULL 的型別推斷 InMemory 驗不到）、不進稽核日誌、
    /// 取消的那一筆寫得進去、每日彙總與保留期（§9 #3）。
    ///
    /// <para><b>隔離</b>：每支測試用自己的推論主機標記（<c>Host</c>），斷言只看自己的列，結束時刪掉。
    /// 彙總測試的資料放在 <b>2091 年以後</b>：整合測試主機會跑真的彙總排程（啟動 60 秒後以「今天」執行），
    /// 未來日期它碰不到——它只彙總今天以前、只刪保留期以前的資料。反過來，這裡以未來的「今天」執行時
    /// 會順手彙總、刪除共用測試庫裡其他測試留下的明細，那些沒有人在斷言，不影響。</para>
    /// </summary>
    [Collection("ScheduleIntegration")]
    public class InferenceUsageIntegrationTests
    {
        private readonly AuthedScheduleFactory _factory;
        public InferenceUsageIntegrationTests(AuthedScheduleFactory factory) => _factory = factory;

        private static string NewHost() => $"http://it-{Guid.NewGuid():N}"[..40] + ":1";

        private async Task<T> DbAsync<T>(Func<ApplicationDbContext, Task<T>> f)
        {
            using var scope = _factory.Services.CreateScope();
            return await f(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>());
        }

        private Task<List<InferenceUsageRecord>> DetailAsync(string host) =>
            DbAsync(db => db.InferenceUsageRecords.AsNoTracking().Where(r => r.Host == host).OrderBy(r => r.StartedAt).ToListAsync());

        private Task<List<InferenceUsageDaily>> DailyAsync(string host) =>
            DbAsync(db => db.InferenceUsageDailies.AsNoTracking().Where(d => d.Host == host)
                .OrderBy(d => d.Day).ThenBy(d => d.Feature).ThenBy(d => d.Stage).ThenBy(d => d.Outcome).ToListAsync());

        private Task CleanupAsync(params string[] hosts) => DbAsync(async db =>
        {
            await db.InferenceUsageRecords.Where(r => hosts.Contains(r.Host)).ExecuteDeleteAsync();
            return await db.InferenceUsageDailies.Where(d => hosts.Contains(d.Host)).ExecuteDeleteAsync();
        });

        private Task InsertAsync(InferenceUsageRecord row) => DbAsync(async db =>
        {
            await InferenceUsageRecorder.InsertAsync(db, row, CancellationToken.None);
            return 0;
        });

        private InferenceUsageRollupJobService Job =>
            _factory.Services.GetServices<IHostedService>().OfType<InferenceUsageRollupJobService>().Single();

        private static InferenceUsageRecord Row(string host, DateTime startedUtc, string correlation,
            string stage = InferenceStage.ChatStream, string feature = "QaAssistant.AskStream",
            string outcome = InferenceOutcome.Completed, string? user = "u-it") => new()
        {
            StartedAt = DateTime.SpecifyKind(startedUtc, DateTimeKind.Utc),
            PlantId = "P1", UserId = user, Feature = feature, Stage = stage, CorrelationKey = correlation,
            Lane = InferenceUsageLane.Interactive, Host = host, Model = "gemma4:latest", Outcome = outcome,
            WaitMs = 20, SlotMs = 1500, LoadMs = 300, PromptEvalMs = 200, EvalMs = 1000, ServerTotalMs = 1500,
            PromptTokens = 800, EvalTokens = 60,
        };

        // ── 寫入 ────────────────────────────────────────────────────────────

        [Fact]
        public async Task 記錄器寫入_數字全空的忙碌紀錄與完整紀錄都寫得進去_不產生稽核紀錄()
        {
            var host = NewHost();
            try
            {
                var recorder = _factory.Services.GetRequiredService<IInferenceUsageRecorder>();
                var auditBefore = await DbAsync(db => db.AuditLogs.IgnoreQueryFilters()
                    .CountAsync(a => a.EntityType == nameof(InferenceUsageRecord)));

                // 忙碌拒絕：除了代碼以外全是 NULL——整欄 NULL 的參數不指定型別會被推成 text 而寫不進 integer 欄位
                await recorder.RecordAsync(new InferenceUsageEntry
                {
                    StartedAtUtc = DateTime.UtcNow, Stage = InferenceStage.Chat, Lane = InferenceUsageLane.Interactive,
                    Host = host, Outcome = InferenceOutcome.Busy, ErrorCategory = InferenceBusyCategory.QueueFull, WaitMs = 3,
                });
                await recorder.RecordAsync(new InferenceUsageEntry
                {
                    StartedAtUtc = DateTime.UtcNow, Stage = InferenceStage.QueryEmbed, Lane = InferenceUsageLane.Interactive,
                    Host = host, Model = "snowflake-arctic-embed2:latest", Outcome = InferenceOutcome.Completed,
                    WaitMs = 1, SlotMs = 195, LoadMs = 138, ServerTotalMs = 194, PromptTokens = 16, InputCount = 2,
                });

                var rows = await DetailAsync(host);
                Assert.Equal(2, rows.Count);
                var busy = rows.Single(r => r.Outcome == InferenceOutcome.Busy);
                Assert.Equal((InferenceBusyCategory.QueueFull, (int?)null, (int?)null), (busy.ErrorCategory, busy.SlotMs, busy.ServerTotalMs));
                var embed = rows.Single(r => r.Stage == InferenceStage.QueryEmbed);
                Assert.Equal((195, 138, 194, 16, 2), (embed.SlotMs, embed.LoadMs, embed.ServerTotalMs, embed.PromptTokens, embed.InputCount));
                // 測試直接呼叫、沒有 HTTP 情境也沒有背景範圍：歸「未歸屬」（只會出現在程式漏接的地方）
                Assert.All(rows, r => Assert.Equal(InferenceUsageRecorder.UnattributedFeature, r.Feature));

                Assert.Equal(auditBefore, await DbAsync(db => db.AuditLogs.IgnoreQueryFilters()
                    .CountAsync(a => a.EntityType == nameof(InferenceUsageRecord))));
            }
            finally { await CleanupAsync(host); }
        }

        private sealed class CancelledRequest : IHttpContextAccessor
        {
            public HttpContext? HttpContext { get; set; }
        }

        [Fact]
        public async Task 請求已取消_取消那一筆照樣寫得進去()
        {
            var host = NewHost();
            try
            {
                using var cts = new CancellationTokenSource();
                cts.Cancel();
                var recorder = new InferenceUsageRecorder(_factory.Services.GetRequiredService<IServiceScopeFactory>(),
                    new CancelledRequest { HttpContext = new DefaultHttpContext { RequestAborted = cts.Token } },
                    NullLogger<InferenceUsageRecorder>.Instance);

                await recorder.RecordAsync(new InferenceUsageEntry
                {
                    StartedAtUtc = DateTime.UtcNow, Stage = InferenceStage.ChatStream, Lane = InferenceUsageLane.Interactive,
                    Host = host, Outcome = InferenceOutcome.Cancelled, WaitMs = 0, SlotMs = 900, Incomplete = true,
                });

                var row = Assert.Single(await DetailAsync(host));
                Assert.Equal((InferenceOutcome.Cancelled, true), (row.Outcome, row.Incomplete));
            }
            finally { await CleanupAsync(host); }
        }

        [Fact]
        public void 四個QA提問端點各自歸到自己的功能鍵()
        {
            // 掛了 AI 限流規則的動作，就是會觸發推論的端點；功能鍵取真正的路由描述，不是手抄一份名單。
            var keys = _factory.Services.GetRequiredService<IActionDescriptorCollectionProvider>()
                .ActionDescriptors.Items.OfType<ControllerActionDescriptor>()
                .Where(a => a.EndpointMetadata.OfType<EnableRateLimitingAttribute>()
                    .Any(r => r.PolicyName == QaAskRateLimitPolicy.Name))
                .Select(InferenceUsageRecorder.FeatureOf)
                .OrderBy(k => k, StringComparer.Ordinal)
                .ToArray();

            Assert.Equal(new[]
            {
                "QaAssistant.Ask", "QaAssistant.AskData", "QaAssistant.AskStream", "QaAssistant.ConfirmData",
            }, keys);
        }

        [Fact]
        public void 正式DI的推論出口接上了用量記錄器()
        {
            // 記錄器是 OllamaClient 的選用參數（null＝不計量，給既有測試替身用）。
            // 改成工廠方法註冊而漏傳時不會有任何錯誤，只是從此一筆都不記——這支守那個接線。
            var client = _factory.Services.GetRequiredService<OllamaClient>();

            Assert.IsType<InferenceUsageRecorder>(client.UsageRecorder);
            Assert.Same(client, _factory.Services.GetRequiredService<ILlmStreamClient>());
        }

        // ── 每日彙總與保留期 ─────────────────────────────────────────────────

        [Fact]
        public async Task 彙總_日界依顯示時區切_重跑不重複計算_晚寫進來的會被補上_不產生稽核紀錄()
        {
            var host = NewHost();
            try
            {
                // 台北 2091-03-01 23:59 與 03-02 00:01（UTC 15:59／16:01）：UTC 是同一天，顯示時區是兩天。
                await InsertAsync(Row(host, new DateTime(2091, 3, 1, 2, 0, 0), "q1", InferenceStage.QueryEmbed));
                await InsertAsync(Row(host, new DateTime(2091, 3, 1, 2, 0, 5), "q1"));
                await InsertAsync(Row(host, new DateTime(2091, 3, 1, 15, 59, 0), "q2"));
                await InsertAsync(Row(host, new DateTime(2091, 3, 1, 16, 1, 0), "q3"));
                var now = new DateTime(2091, 3, 10, 1, 0, 0, DateTimeKind.Utc);
                // 比前後差、不比絕對值：共用測試庫可能留有別次執行的列（突變驗證時真的留下過 33 筆）
                var auditBefore = await DbAsync(db => db.AuditLogs.IgnoreQueryFilters()
                    .CountAsync(a => a.EntityType == nameof(InferenceUsageDaily)));

                var first = await Job.RunOnceAsync(now, CancellationToken.None);

                Assert.Contains(new DateOnly(2091, 3, 1), first.AggregatedDays);
                Assert.Contains(new DateOnly(2091, 3, 2), first.AggregatedDays);
                var daily = await DailyAsync(host);
                Assert.Equal(3, daily.Where(d => d.Day == new DateOnly(2091, 3, 1)).Sum(d => d.Calls));
                Assert.Equal(2, daily.Where(d => d.Day == new DateOnly(2091, 3, 1)).Sum(d => d.Questions));
                Assert.Equal(1, daily.Where(d => d.Day == new DateOnly(2091, 3, 2)).Sum(d => d.Calls));
                Assert.Equal(4, (await DetailAsync(host)).Count);   // 保留期內的明細不刪

                // 同一天重跑：整天覆寫，不會變成兩倍
                await Job.RunOnceAsync(now, CancellationToken.None);
                Assert.Equal(4, (await DailyAsync(host)).Sum(d => d.Calls));

                // 跨午夜才結束的呼叫晚寫進來（開始時間在最後彙總的那一天）：下一輪補上
                await InsertAsync(Row(host, new DateTime(2091, 3, 1, 16, 30, 0), "q4"));
                await Job.RunOnceAsync(now, CancellationToken.None);
                Assert.Equal(2, (await DailyAsync(host)).Where(d => d.Day == new DateOnly(2091, 3, 2)).Sum(d => d.Calls));

                Assert.Equal(auditBefore, await DbAsync(db => db.AuditLogs.IgnoreQueryFilters()
                    .CountAsync(a => a.EntityType == nameof(InferenceUsageDaily))));
            }
            finally { await CleanupAsync(host); }
        }

        [Fact]
        public async Task 保留期_明細先彙總再刪_彙總超過保留年數後刪除()
        {
            var host = NewHost();
            try
            {
                await InsertAsync(Row(host, new DateTime(2092, 1, 5, 3, 0, 0), "a"));
                await InsertAsync(Row(host, new DateTime(2092, 1, 5, 3, 1, 0), "b", user: "u-other"));

                // 100 天後才第一次跑（停機很久）：明細已超過 90 天，但一定先彙總才刪
                var r1 = await Job.RunOnceAsync(new DateTime(2092, 4, 14, 1, 0, 0, DateTimeKind.Utc), CancellationToken.None);

                Assert.Contains(new DateOnly(2092, 1, 5), r1.AggregatedDays);
                Assert.Empty(await DetailAsync(host));
                var daily = Assert.Single(await DailyAsync(host));
                Assert.Equal((2, 2, 2400L), (daily.Calls, daily.Questions, daily.InferenceMs));

                // 三年又一天後：彙總也到期
                await Job.RunOnceAsync(new DateTime(2095, 1, 6, 1, 0, 0, DateTimeKind.Utc), CancellationToken.None);
                Assert.Empty(await DailyAsync(host));
            }
            finally { await CleanupAsync(host); }
        }

        [Fact]
        public async Task 停機多日後一次補跑_與每天跑一次的彙總數字相同()
        {
            var daily = NewHost();
            var once = NewHost();
            try
            {
                // 同一組資料放在兩個年份、兩個主機標記：一組每天跑，一組停機兩百天後一次補跑（明細早已過期）。
                async Task SeedAsync(string host, int year)
                {
                    for (var d = 1; d <= 3; d++)
                    for (var i = 0; i < d + 1; i++)
                    {
                        var at = new DateTime(year, 5, d, 1 + i, 0, 0);
                        await InsertAsync(Row(host, at, $"{year}-{d}-{i}", InferenceStage.QueryEmbed, "QaAssistant.Ask"));
                        await InsertAsync(Row(host, at.AddSeconds(2), $"{year}-{d}-{i}", InferenceStage.Chat, "QaAssistant.Ask",
                            outcome: i == 0 ? InferenceOutcome.Discarded : InferenceOutcome.Completed));
                    }
                }

                await SeedAsync(daily, 2093);
                for (var d = 2; d <= 4; d++)
                    await Job.RunOnceAsync(new DateTime(2093, 5, d, 1, 0, 0, DateTimeKind.Utc), CancellationToken.None);

                await SeedAsync(once, 2094);
                await Job.RunOnceAsync(new DateTime(2094, 11, 20, 1, 0, 0, DateTimeKind.Utc), CancellationToken.None);
                Assert.Empty(await DetailAsync(once));

                static object Shape(InferenceUsageDaily x) => new
                {
                    x.Day.Month, x.Day.Day, x.Feature, x.Stage, x.Outcome, x.PlantId, x.Model, x.Calls, x.Questions,
                    x.IncompleteCalls, x.WaitMs, x.SlotMs, x.LoadMs, x.InferenceMs, x.ServerTotalMs, x.PromptTokens, x.EvalTokens,
                };
                var a = (await DailyAsync(daily)).Select(Shape).ToList();
                var b = (await DailyAsync(once)).Select(Shape).ToList();

                Assert.NotEmpty(a);
                Assert.Equal(System.Text.Json.JsonSerializer.Serialize(a), System.Text.Json.JsonSerializer.Serialize(b));
            }
            finally { await CleanupAsync(daily, once); }
        }
    }
}
