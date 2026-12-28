using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Identity;
using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SmartFactory.MES.Data;
using SmartFactory.MES.IntegrationTests.MFG;
using SmartFactory.MES.Models;
using SmartFactory.MES.Modules.RPT.Controllers;
using SmartFactory.MES.Modules.RPT.Models;
using SmartFactory.MES.Modules.RPT.Services;
using SmartFactory.MES.Modules.RPT.Services.AiUsage;
using SmartFactory.MES.Modules.RPT.Services.Jobs;
using SmartFactory.MES.Services.Ai;
using Xunit;

namespace SmartFactory.MES.IntegrationTests.RPT
{
    /// <summary>
    /// 「AI 用量」畫面（B6 第 5 步）走真 PostgreSQL：明細與每日彙總的接法、權限、匯出不含使用者、
    /// 每日排程順帶的容量提示。
    ///
    /// <para><b>隔離</b>與 <see cref="InferenceUsageIntegrationTests"/> 相同：每支測試用自己的推論主機標記，
    /// 以主機篩選只看自己的列，結束時刪掉。直接呼叫服務的測試放在 <b>2092 年以後</b>（真的彙總排程碰不到未來日期）；
    /// 經 HTTP 的測試只能用「現在」，所以只斷言自己那台主機的內容。</para>
    /// </summary>
    [Collection("ScheduleIntegration")]
    public class AiUsageIntegrationTests
    {
        private const string AdminRoleId = "1";
        private readonly AuthedScheduleFactory _factory;
        public AiUsageIntegrationTests(AuthedScheduleFactory factory) => _factory = factory;

        private static string NewHost() => $"http://ai-{Guid.NewGuid():N}"[..40] + ":1";

        private async Task<T> DbAsync<T>(Func<ApplicationDbContext, Task<T>> f)
        {
            using var scope = _factory.Services.CreateScope();
            return await f(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>());
        }

        private Task CleanupAsync(params string[] hosts) => DbAsync(async db =>
        {
            await db.InferenceUsageRecords.Where(r => hosts.Contains(r.Host)).ExecuteDeleteAsync();
            return await db.InferenceUsageDailies.Where(d => hosts.Contains(d.Host)).ExecuteDeleteAsync();
        });

        private Task InsertAsync(params InferenceUsageRecord[] rows) => DbAsync(async db =>
        {
            foreach (var r in rows) await InferenceUsageRecorder.InsertAsync(db, r, CancellationToken.None);
            return 0;
        });

        /// <summary>每日彙總只由排程以 SQL 寫入；測試照樣用 SQL，不經 SaveChanges（不留稽核紀錄）。</summary>
        private Task InsertDailyAsync(string host, DateOnly day, string outcome, int calls, int questions, long inferenceMs) =>
            DbAsync(db => db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "InferenceUsageDailies"
                  ("Day","PlantId","Feature","Stage","Host","Model","Outcome","Calls","Questions","IncompleteCalls",
                   "WaitMs","SlotMs","LoadMs","InferenceMs","ServerTotalMs","PromptTokens","EvalTokens","InputCount","AggregatedAt")
                VALUES ({day}, 'P1', 'QaAssistant.AskStream', {InferenceStage.ChatStream}, {host}, 'gemma4:latest', {outcome},
                        {calls}, {questions}, 0, 0, 0, 0, {inferenceMs}, 0, 0, 0, 0, {DateTime.UtcNow})
                """));

        private static InferenceUsageRecord Row(string host, DateTime startedUtc, string? user = "u-ai-it",
            string outcome = InferenceOutcome.Completed, string? category = null, int waitMs = 20) => new()
        {
            StartedAt = DateTime.SpecifyKind(startedUtc, DateTimeKind.Utc),
            PlantId = "P1", UserId = user, Feature = "QaAssistant.AskStream", Stage = InferenceStage.ChatStream,
            CorrelationKey = Guid.NewGuid().ToString("N"), Lane = InferenceUsageLane.Interactive, Host = host,
            Model = "gemma4:latest", Outcome = outcome, ErrorCategory = category,
            WaitMs = waitMs,
            SlotMs = outcome == InferenceOutcome.Completed ? 1500 : null,
            LoadMs = outcome == InferenceOutcome.Completed ? 300 : null,
            PromptEvalMs = outcome == InferenceOutcome.Completed ? 200 : null,
            EvalMs = outcome == InferenceOutcome.Completed ? 1000 : null,
            ServerTotalMs = outcome == InferenceOutcome.Completed ? 1500 : null,
            PromptTokens = outcome == InferenceOutcome.Completed ? 800 : null,
            EvalTokens = outcome == InferenceOutcome.Completed ? 60 : null,
        };

        private static DateTime TaipeiNoonUtc(DateOnly day) => InferenceUsageDays.DayStartUtc(day).AddHours(12);

        // ── 兩種來源的接法 ──────────────────────────────────────────────────

        [Fact]
        public async Task 期間超過明細範圍時_較早日子讀彙總_明細那幾天不再讀彙總()
        {
            var host = NewHost();
            try
            {
                var d = (int n) => new DateOnly(2092, 3, n);
                // 3/4、3/5 只剩彙總（明細已過保留期）；3/6 起有明細——3/6 那筆彙總（999 次）不得再被讀進來
                await InsertDailyAsync(host, d(4), InferenceOutcome.Completed, calls: 10, questions: 2, inferenceMs: 10_000);
                await InsertDailyAsync(host, d(5), InferenceOutcome.Busy, calls: 10, questions: 0, inferenceMs: 0);
                await InsertDailyAsync(host, d(6), InferenceOutcome.Completed, calls: 999, questions: 999, inferenceMs: 999_000);
                await InsertAsync(
                    Row(host, TaipeiNoonUtc(d(6))),
                    Row(host, TaipeiNoonUtc(d(7))),
                    Row(host, TaipeiNoonUtc(d(9)), outcome: InferenceOutcome.Busy, category: InferenceBusyCategory.QueueFull, waitMs: 15_000));

                using var scope = _factory.Services.CreateScope();
                var svc = scope.ServiceProvider.GetRequiredService<IAiUsageReportService>();
                var vm = await svc.BuildAsync(AiUsagePeriods.Days7, host, TaipeiNoonUtc(d(10)));

                Assert.Equal(InferenceUsageDays.DayStartUtc(d(4)), vm.WindowStartUtc);
                Assert.True(vm.DetailPartial);
                Assert.Equal(InferenceUsageDays.DayStartUtc(d(6)), vm.DetailFromUtc);

                Assert.Equal(10 + 10 + 3, vm.Calls);
                Assert.Equal(10 + 1, vm.Busy);
                Assert.Equal(2 + 3, vm.Questions);                 // 被拒的那題也是有人問了（需求沒被滿足）
                Assert.Equal(10_000 + 2 * 1200, vm.InferenceMs);   // 推論時間＝讀提示＋生成，不含載入
                Assert.Equal(2 * 300, vm.LoadMs);

                // 只有明細才算得出的區塊只看 3/6 之後：等候中位數取自明細三筆（20、20、15000）
                Assert.Equal(20, vm.WaitP50Ms);
                var feature = Assert.Single(vm.Features);
                Assert.Equal(("QaAssistant.AskStream", InferenceStage.ChatStream), (feature.Feature, feature.Stage));
                Assert.Contains(host, vm.Hosts);
            }
            finally { await CleanupAsync(host); }
        }

        [Fact]
        public async Task 明細涵蓋整個期間時不讀彙總()
        {
            var host = NewHost();
            try
            {
                var d = (int n) => new DateOnly(2092, 4, n);
                await InsertAsync(Row(host, TaipeiNoonUtc(d(1))), Row(host, TaipeiNoonUtc(d(3))));
                // 明細在的日子也有彙總（排程彙總過、還沒到刪除期）：不得重複計算
                await InsertDailyAsync(host, d(1), InferenceOutcome.Completed, calls: 1, questions: 1, inferenceMs: 1200);

                using var scope = _factory.Services.CreateScope();
                var vm = await scope.ServiceProvider.GetRequiredService<IAiUsageReportService>()
                    .BuildAsync(AiUsagePeriods.Days7, host, TaipeiNoonUtc(d(4)));

                Assert.False(vm.DetailPartial);
                Assert.Equal(2, vm.Calls);
            }
            finally { await CleanupAsync(host); }
        }

        // ── 畫面、權限、匯出 ────────────────────────────────────────────────

        private static async Task SetPermissionAsync(ApplicationDbContext db, bool canRead, bool canPrint)
        {
            var perm = await db.MenuPermissions.FirstOrDefaultAsync(p => p.RoleId == AdminRoleId && p.MenuKey == "AiUsage");
            if (perm == null)
            {
                perm = new MenuPermission { RoleId = AdminRoleId, MenuKey = "AiUsage" };
                db.MenuPermissions.Add(perm);
            }
            perm.CanRead = canRead;
            perm.CanPrint = canPrint;
            await db.SaveChangesAsync();
        }

        [Fact]
        public async Task 管理員看得到畫面_匯出只有彙總不含使用者()
        {
            var host = NewHost();
            const string secretUser = "u-ai-secret-7f3c";
            try
            {
                await DbAsync(async db => { await SetPermissionAsync(db, true, true); return 0; });
                var now = DateTime.UtcNow;
                await InsertAsync(Row(host, now.AddMinutes(-30), secretUser), Row(host, now.AddMinutes(-20), secretUser));

                var client = _factory.CreateClient();
                var page = await client.GetAsync($"/AiUsage?period=24h&host={Uri.EscapeDataString(host)}");
                Assert.Equal(HttpStatusCode.OK, page.StatusCode);
                var html = await page.Content.ReadAsStringAsync();
                Assert.Contains("id=\"featureTable\"", html);
                Assert.Contains("id=\"occupancyGrid\"", html);
                Assert.Contains("id=\"exportBtn\"", html);
                Assert.DoesNotContain(secretUser, html);

                var res = await client.GetAsync($"/AiUsage/Export?period=24h&host={Uri.EscapeDataString(host)}");
                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                Assert.Equal("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", res.Content.Headers.ContentType?.MediaType);

                using var wb = new XLWorkbook(await res.Content.ReadAsStreamAsync());
                var cells = wb.Worksheets.SelectMany(ws => ws.CellsUsed()).Select(c => c.GetString()).ToList();
                Assert.Contains(cells, c => c == "2");   // 兩次呼叫確實匯出了
                Assert.DoesNotContain(cells, c => c.Contains(secretUser, StringComparison.Ordinal));
            }
            finally { await CleanupAsync(host); }
        }

        [Fact]
        public async Task 沒有讀取權限時擋下來_沒有列印權限時不能匯出()
        {
            try
            {
                await DbAsync(async db => { await SetPermissionAsync(db, false, false); return 0; });
                var client = _factory.CreateClient();
                // Forbid() 在有登入的情況下是 403；302 代表驗證掉了，那不是「權限有擋」
                Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/AiUsage")).StatusCode);

                await DbAsync(async db => { await SetPermissionAsync(db, true, false); return 0; });
                var page = await client.GetAsync("/AiUsage");
                Assert.Equal(HttpStatusCode.OK, page.StatusCode);
                Assert.DoesNotContain("id=\"exportBtn\"", await page.Content.ReadAsStringAsync());
                Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/AiUsage/Export")).StatusCode);
            }
            finally
            {
                await DbAsync(async db => { await SetPermissionAsync(db, true, true); return 0; });
            }
        }

        // ── 指定使用者查詢（第 6 步、D7）────────────────────────────────────

        private const string NonAdminRole = "ITEST-AIU-VIEWER";   // 勾了「AI 用量」讀取、但不是系統管理員

        private static async Task<string> TokenAsync(HttpClient client)
        {
            // 防偽 token 綁使用者、不綁頁面：從任何一頁拿都可以。非管理員的「AI 用量」頁沒有查詢表單，
            // 改從個人設定頁拿（每個登入者都進得去），以免「拿不到 token」被誤當成權限擋下
            foreach (var url in new[] { "/AiUsage", "/UserSettings" })
            {
                var res = await client.GetAsync(url);
                if (!res.IsSuccessStatusCode) continue;
                var m = Regex.Match(await res.Content.ReadAsStringAsync(), "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"");
                if (m.Success) return m.Groups[1].Value;
            }
            Assert.Fail("未能取得 AntiForgery token");
            return "";
        }

        private static async Task<HttpResponseMessage> QueryUserAsync(HttpClient client, string? userId, string period = "24h")
        {
            var token = await TokenAsync(client);
            var form = new Dictionary<string, string> { ["period"] = period };
            if (userId is not null) form["userId"] = userId;
            var req = new HttpRequestMessage(HttpMethod.Post, "/AiUsage/UserRecords") { Content = new FormUrlEncodedContent(form) };
            req.Headers.Add("RequestVerificationToken", token);
            req.Headers.Add("X-Requested-With", "XMLHttpRequest");
            return await client.SendAsync(req);
        }

        private Task<List<AuditLog>> QueryAuditsAsync(DateTime sinceUtc) => DbAsync(db =>
            db.AuditLogs.IgnoreQueryFilters().AsNoTracking()
                .Where(a => a.EntityType == AiUsageController.UserQueryAuditEntityType && a.Timestamp >= sinceUtc)
                .ToListAsync());

        private Task DeleteAuditsAsync(DateTime sinceUtc) => DbAsync(db =>
            db.AuditLogs.IgnoreQueryFilters()
                .Where(a => a.EntityType == AiUsageController.UserQueryAuditEntityType && a.Timestamp >= sinceUtc)
                .ExecuteDeleteAsync());

        [Fact]
        public async Task 指定使用者查詢_系統管理員查詢時寫稽核事件_只列那一位()
        {
            var host = NewHost();
            var target = "u-aiq-" + Guid.NewGuid().ToString("N")[..8];
            var other = "u-aiq-" + Guid.NewGuid().ToString("N")[..8];
            var since = DateTime.UtcNow.AddSeconds(-30);   // WSL 時鐘會回撥：起點放寬
            try
            {
                await DbAsync(async db => { await SetPermissionAsync(db, true, true); return 0; });
                var now = DateTime.UtcNow;
                await InsertAsync(
                    Row(host, now.AddMinutes(-50), target),
                    Row(host, now.AddMinutes(-40), target, InferenceOutcome.Busy, InferenceBusyCategory.QueueFull),
                    Row(host, now.AddMinutes(-30), target),
                    Row(host, now.AddMinutes(-20), other),
                    Row(host, now.AddMinutes(-10), other));
                var before = (await QueryAuditsAsync(since)).Count(a => a.EntityId == target);

                var client = _factory.CreateClient();
                var page = await client.GetStringAsync("/AiUsage");
                Assert.Contains("id=\"userQuery\"", page);   // 系統管理員看得到查詢區塊

                var res = await QueryUserAsync(client, target);
                var html = await res.Content.ReadAsStringAsync();
                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                Assert.Contains("data-total=\"3\"", html);           // 只有那一位的三筆，另一位的兩筆不在裡面
                Assert.Equal(3, Regex.Matches(html, "<tr>").Count - 1);   // 扣掉表頭
                Assert.Contains(InferenceBusyCategory.QueueFull, html);

                var audits = (await QueryAuditsAsync(since)).Where(a => a.EntityId == target).ToList();
                Assert.Equal(before + 1, audits.Count);
                var log = audits.OrderByDescending(a => a.Timestamp).First();
                var adminId = await DbAsync(db => db.Users.Where(u => u.UserName == "admin").Select(u => u.Id).SingleAsync());
                Assert.Equal(adminId, log.UserId);                       // 查詢者
                Assert.Equal("admin", log.UserName);
                Assert.Contains(AuditAction.All, a => a == log.Action);
                Assert.Contains("\"TargetUserId\":\"" + target + "\"", log.Changes);   // 對象
                Assert.Contains("\"Period\":\"24h\"", log.Changes);                  // 期間
                Assert.Contains("\"Records\":3", log.Changes);
            }
            finally
            {
                await CleanupAsync(host);
                await DeleteAuditsAsync(since);
            }
        }

        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData(null)]
        public async Task 指定使用者查詢_空白使用者被拒_不退化成全部使用者(string? userId)
        {
            var host = NewHost();
            var since = DateTime.UtcNow.AddSeconds(-30);
            try
            {
                await DbAsync(async db => { await SetPermissionAsync(db, true, true); return 0; });
                await InsertAsync(Row(host, DateTime.UtcNow.AddMinutes(-5), "u-aiq-blank"));
                var before = (await QueryAuditsAsync(since)).Count;

                var res = await QueryUserAsync(_factory.CreateClient(), userId);
                Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
                Assert.DoesNotContain("userRecordsTable", await res.Content.ReadAsStringAsync());
                Assert.Equal(before, (await QueryAuditsAsync(since)).Count);   // 被拒的不算一次查詢
            }
            finally
            {
                await CleanupAsync(host);
                await DeleteAuditsAsync(since);
            }
        }

        [Fact]
        public async Task 指定使用者查詢_沒有讀取權限時403()
        {
            var since = DateTime.UtcNow.AddSeconds(-30);
            try
            {
                await DbAsync(async db => { await SetPermissionAsync(db, false, false); return 0; });
                var res = await QueryUserAsync(_factory.CreateClient(), "u-aiq-any");
                Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
                Assert.Empty((await QueryAuditsAsync(since)).Where(a => a.EntityId == "u-aiq-any"));
            }
            finally
            {
                await DbAsync(async db => { await SetPermissionAsync(db, true, true); return 0; });
                await DeleteAuditsAsync(since);
            }
        }

        /// <summary>
        /// 選單權限授給其他角色時，那些角色只看得到彙總（D7）。測試身分（種子 admin）暫時把作用中角色切到
        /// 一個勾了「AI 用量」讀取的非管理員角色；整合測試不平行執行（AssemblyInfo），跑完一定切回來。
        /// 畫面本身要回 200——證明擋下查詢的是「不是系統管理員」，不是選單權限。
        /// </summary>
        [Fact]
        public async Task 指定使用者查詢_有選單權限但不是系統管理員_只看彙總_查詢被拒()
        {
            var since = DateTime.UtcNow.AddSeconds(-30);
            string? originalRole = null;
            string adminId = "";
            try
            {
                await DbAsync(async db =>
                {
                    var admin = await db.Users.SingleAsync(u => u.UserName == "admin");
                    adminId = admin.Id;
                    originalRole = admin.ActiveRoleId;
                    if (!await db.Roles.AnyAsync(r => r.Id == NonAdminRole))
                        db.Roles.Add(new ApplicationRole { Id = NonAdminRole, Name = NonAdminRole, NormalizedName = NonAdminRole });
                    if (!await db.UserRoles.AnyAsync(ur => ur.UserId == admin.Id && ur.RoleId == NonAdminRole))
                        db.UserRoles.Add(new IdentityUserRole<string> { UserId = admin.Id, RoleId = NonAdminRole });
                    if (!await db.MenuPermissions.AnyAsync(p => p.RoleId == NonAdminRole && p.MenuKey == "AiUsage"))
                        db.MenuPermissions.Add(new MenuPermission { RoleId = NonAdminRole, MenuKey = "AiUsage", CanRead = true, CanPrint = true });
                    admin.ActiveRoleId = NonAdminRole;
                    await db.SaveChangesAsync();
                    return 0;
                });

                var client = _factory.CreateClient();
                var page = await client.GetAsync("/AiUsage");
                Assert.Equal(HttpStatusCode.OK, page.StatusCode);
                var html = await page.Content.ReadAsStringAsync();
                Assert.Contains("id=\"overview\"", html);            // 彙總照常（期間內可能沒有資料，所以不看依功能的表）
                Assert.Contains("id=\"concentration\"", html);
                Assert.DoesNotContain("id=\"userQuery\"", html);     // 沒有查詢區塊

                var res = await QueryUserAsync(client, "u-aiq-any");
                Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
                Assert.Empty((await QueryAuditsAsync(since)).Where(a => a.EntityId == "u-aiq-any"));
            }
            finally
            {
                await DbAsync(async db =>
                {
                    await db.Users.Where(u => u.UserName == "admin")
                        .ExecuteUpdateAsync(x => x.SetProperty(u => u.ActiveRoleId, originalRole ?? AdminRoleId));
                    await db.MenuPermissions.Where(p => p.RoleId == NonAdminRole).ExecuteDeleteAsync();
                    await db.UserRoles.Where(ur => ur.RoleId == NonAdminRole).ExecuteDeleteAsync();
                    return await db.Roles.Where(r => r.Id == NonAdminRole).ExecuteDeleteAsync();
                });
                await DeleteAuditsAsync(since);
            }
        }

        // ── 每日排程順帶的容量提示 ───────────────────────────────────────────

        [Fact]
        public async Task 每日排程評估前一日容量_名額不足不計本人已有一則()
        {
            var host = NewHost();
            try
            {
                var yesterday = new DateOnly(2093, 6, 10);
                var at = TaipeiNoonUtc(yesterday);
                var rows = Enumerable.Range(0, 30).Select(i => Row(host, at.AddSeconds(i)))
                    .Concat(Enumerable.Range(0, 5).Select(i => Row(host, at.AddMinutes(1).AddSeconds(i),
                        outcome: InferenceOutcome.Busy, category: InferenceBusyCategory.QueueFull, waitMs: 0)))
                    .Concat(Enumerable.Range(0, 40).Select(i => Row(host, at.AddMinutes(2).AddSeconds(i),
                        outcome: InferenceOutcome.Busy, category: InferenceBusyCategory.UserInFlight, waitMs: 0)))
                    .ToArray();
                await InsertAsync(rows);

                var job = _factory.Services.GetServices<IHostedService>().OfType<InferenceUsageRollupJobService>().Single();
                var result = await job.RunOnceAsync(TaipeiNoonUtc(yesterday.AddDays(1)), CancellationToken.None);

                var cap = Assert.IsType<CapacityAssessment>(result.Capacity);
                Assert.Equal(yesterday, cap.Day);
                Assert.Equal((35, 5), (cap.InteractiveCalls, cap.BusyRejections));   // 40 次「本人已有一則」不算
                Assert.True(cap.ShortageByBusy);                                      // 5／35＝14% ＞ 5%
            }
            finally { await CleanupAsync(host); }
        }
    }
}
