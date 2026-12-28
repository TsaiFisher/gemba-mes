using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SmartFactory.MES.Data;
using SmartFactory.MES.Modules.BAS.Models;
using SmartFactory.MES.Modules.BAS.Services;
using SmartFactory.MES.Modules.MFG.Models;
using SmartFactory.MES.Modules.MFG.Services;
using SmartFactory.MES.Services;
using Xunit;

namespace SmartFactory.MES.IntegrationTests.MFG
{
    /// <summary>
    /// 交期試算第 3 步在真的 PostgreSQL 上（delivery-whatif-b3.md §6「一致性」）：
    /// 讀取段算出的加班空間 → 試算方案 → 把方案的加班照工作日曆畫面的作法寫進資料庫（機台層表頭＋重建當天時段）
    /// → 跑正式排程，目標批完工＝方案預估。另驗紀錄寫得進 timestamptz（交期是畫面送來、未標時區的當地時刻）、
    /// 修剪走 ExecuteDelete。
    ///
    /// <para>獨立廠別 SWIF；時鐘固定在明天 08:00（不受執行當下時刻影響），每天都排正班 08–12、13–17。
    /// 目標批 T 在 A1 上一道 12 小時工序：基準第 2 天 12:00 完工；交期第 2 天 10:00 → 第 1 天要加班 2 小時。</para>
    /// </summary>
    [Collection("ScheduleIntegration")]
    public class DeliveryWhatIfIntegrationTests
    {
        private const string Plant = "SWIF";
        private const string Wc = "SWIF-WA";
        private const string Machine = "SWIF-A1";
        private readonly AuthedScheduleFactory _factory;

        public DeliveryWhatIfIntegrationTests(AuthedScheduleFactory factory) => _factory = factory;

        private static readonly DateTime Today = DateTime.Today.AddDays(1).AddHours(8);   // Kind＝Unspecified，與畫面相同
        private static DateTime At(int day, int hour) => Today.Date.AddDays(day).AddHours(hour);
        private static DateTime Utc(DateTime t) => DateTime.SpecifyKind(t, DateTimeKind.Utc);

        [Fact]
        public async Task 方案的加班寫進日曆後跑正式排程_完工等於方案預估_紀錄存得進去_比對一致()
        {
            using var scope = _factory.Services.CreateScope();
            var sp = scope.ServiceProvider;
            var db = sp.GetRequiredService<ApplicationDbContext>();
            await PurgeAsync(db);
            long? renderedRunId = null;
            try
            {
                await SeedAsync(db);
                db.DeliveryWhatIfRuns.Add(new DeliveryWhatIfRun
                {
                    PlantId = Plant, BatchId = "OLD", Rule = "Priority",
                    CreatedAt = DateTime.UtcNow.AddDays(-DeliveryWhatIfRun.RetentionDays - 1),
                });
                await db.SaveChangesAsync();
                db.ChangeTracker.Clear();

                var svc = new DeliveryWhatIfService(db, sp.GetRequiredService<ISchedulingEngine>(),
                                                    sp.GetRequiredService<IPlantParamService>(), new FixedClock(Today));

                var outcome = await svc.RunAsync(new DeliveryWhatIfCommand(
                    Plant, "SWIF-T", At(1, 10),
                    new DeliveryWhatIfOptions(AllowPriority: false, AllowUnlock: false, MaxOvertimeMinutesPerDay: 180), "u1"));
                var r = outcome.Result;
                Assert.Equal(At(1, 12), r.Baseline.Completion);
                Assert.False(r.BaselineMeetsDue);
                var plan = Assert.Single(r.Plans, p => p.Kind == WhatIfPlanKind.OvertimeOnly);
                Assert.True(plan.MeetsDue);
                var grants = plan.Levers.Overtime!;
                Assert.All(grants, g => Assert.Equal(Machine, g.Resource));

                // 紀錄：交期以當地時刻存（標 UTC，與派工起訖同慣例），舊紀錄被 ExecuteDelete 刪掉
                var runs = await db.DeliveryWhatIfRuns.IgnoreQueryFilters().AsNoTracking().Where(x => x.PlantId == Plant).ToListAsync();
                var run = Assert.Single(runs);
                Assert.Equal(outcome.RunId, run.RunId);
                Assert.Equal(At(1, 10), DateTime.SpecifyKind(run.DueBy, DateTimeKind.Unspecified));
                Assert.False(await svc.IsStaleAsync(run));

                // 照工作日曆畫面的作法套用：機台層表頭＋重建當天時段（加班接在最後一段之後）
                foreach (var g in grants)
                {
                    db.WorkCalendars.Add(new WorkCalendar
                        { PlantId = Plant, WorkCenterId = Wc, MachineCode = Machine, Date = g.Date, TM_WKS = 8, TM_WKO = g.Minutes / 60m });
                    db.WorkCalendarSegments.Add(new WorkCalendarSegment
                        { PlantId = Plant, WorkCenterId = Wc, MachineCode = Machine, Date = g.Date, Seq = 1, StartMinute = 480, EndMinute = 720 });
                    db.WorkCalendarSegments.Add(new WorkCalendarSegment
                        { PlantId = Plant, WorkCenterId = Wc, MachineCode = Machine, Date = g.Date, Seq = 2, StartMinute = 780, EndMinute = 1020 + g.Minutes });
                }
                await db.SaveChangesAsync();
                Assert.True(await svc.IsStaleAsync(run));   // 日曆變了，紀錄過時

                // 套用後比對（第 4 步）：PostgreSQL 上跑一次比對的查詢（InMemory 不驗證 SQL 翻譯）。
                // 資料截至往前挪一小時：「試算之後重跑過排程」以兩邊的資料截至比先後，避開時鐘回撥
                var planNo = r.Plans.ToList().IndexOf(plan) + 1;
                run.DataAsOf = run.DataAsOf.AddHours(-1);
                var before = await svc.CompareAsync(run, planNo);
                Assert.Equal(WhatIfScheduleState.NotRerun, before.Schedule);
                Assert.All(before.Items, i => Assert.Equal(WhatIfItemState.Done, i.State));   // 日曆已排上加班

                var engine = sp.GetRequiredService<ISchedulingEngine>();
                await engine.RunAsync(Plant, ScheduleRule.Priority, Today);
                var end = await db.Dispatches.IgnoreQueryFilters().AsNoTracking()
                    .Where(d => d.PlantId == Plant).MaxAsync(d => d.ScheduledEnd);
                Assert.Equal(plan.Outcome.Completion, DateTime.SpecifyKind(end!.Value, DateTimeKind.Unspecified));

                db.ChangeTracker.Clear();
                var after = await svc.CompareAsync(run, planNo);
                Assert.Equal(WhatIfScheduleState.Fresh, after.Schedule);
                Assert.True(after.Consistent);
                Assert.Equal(plan.Outcome.Completion, after.Target!.Actual.End);
                Assert.Equal(DateTimeKind.Unspecified, after.Target.Actual.End!.Value.Kind);

                // 畫面：控制器測試只驗到回傳 PartialView、不渲染 Razor。複製一筆到登入使用者的廠（P1），
                // 以 HTTP 實際渲染結果與比對片段（P1 沒有這批的派工：目前排程是「已無未完工派工」，照樣要畫得出來）
                var copy = new DeliveryWhatIfRun
                {
                    PlantId = "P1", BatchId = run.BatchId, DueBy = run.DueBy, Rule = run.Rule, DataAsOf = run.DataAsOf,
                    WindowFrom = run.WindowFrom, WindowTo = run.WindowTo, CalendarFingerprint = run.CalendarFingerprint,
                    OptionsJson = run.OptionsJson, ResultJson = run.ResultJson, PlanCount = run.PlanCount, CreatedAt = DateTime.UtcNow,
                };
                db.DeliveryWhatIfRuns.Add(copy);
                await db.SaveChangesAsync();
                renderedRunId = copy.RunId;
                var client = _factory.CreateClient();
                client.DefaultRequestHeaders.Add("X-Requested-With", "XMLHttpRequest");
                var details = await client.GetAsync($"/DeliveryWhatIf/Details/{copy.RunId}");
                Assert.Equal(System.Net.HttpStatusCode.OK, details.StatusCode);
                Assert.Contains("toggleWhatIfCompare", await details.Content.ReadAsStringAsync());
                var compare = await client.GetAsync($"/DeliveryWhatIf/Compare?id={copy.RunId}&plan={planNo}");
                Assert.Equal(System.Net.HttpStatusCode.OK, compare.StatusCode);
                var html = await compare.Content.ReadAsStringAsync();
                Assert.Contains("whatif-compare", html);
                Assert.Contains(Machine, html);   // 加班項目畫出來了
                Assert.Equal(System.Net.HttpStatusCode.NotFound,
                    (await client.GetAsync($"/DeliveryWhatIf/Compare?id={copy.RunId}&plan=0")).StatusCode);
            }
            finally
            {
                await PurgeAsync(db);
                if (renderedRunId is { } rid)
                    await db.DeliveryWhatIfRuns.IgnoreQueryFilters().Where(x => x.RunId == rid).ExecuteDeleteAsync();
            }
        }

        private sealed class FixedClock(DateTime now) : IDateTimeService
        {
            public DateTime Now => now;
            public DateTime ToLocalTime(DateTime utcTime) => utcTime;
            public DateTime ToUtcTime(DateTime localTime) => localTime;
            public DateOnly GetLocalDate(string? timeZoneId = null) => DateOnly.FromDateTime(now);
        }

        private static async Task SeedAsync(ApplicationDbContext db)
        {
            if (!await db.WorkCenters.IgnoreQueryFilters().AnyAsync(w => w.WorkCenterCode == Wc))
            {
                db.WorkCenters.Add(new WorkCenter { WorkCenterCode = Wc, WorkCenterName = Wc, IsActive = true, PlantId = Plant });
                db.WorkCenterMachines.Add(new WorkCenterMachine
                    { WorkCenterCode = Wc, MachineCode = Machine, MachineName = Machine, MachineStatus = MachineStatus.Available });
            }
            if (!await db.Routings.IgnoreQueryFilters().AnyAsync(r => r.RoutingId == "SWIF-R"))
                db.Routings.Add(new Routing { RoutingId = "SWIF-R", ProductCode = "SWIF-P", PlantId = Plant });
            var from = DateOnly.FromDateTime(Today);
            for (var i = -1; i <= ScheduleFreshness.WindowDays + 5; i++)
            {
                var date = from.AddDays(i);
                db.WorkCalendars.Add(new WorkCalendar { PlantId = Plant, Date = date, TM_WKS = 8, TM_WKO = 0 });
                db.WorkCalendarSegments.Add(new WorkCalendarSegment { PlantId = Plant, Date = date, Seq = 1, StartMinute = 480, EndMinute = 720 });
                db.WorkCalendarSegments.Add(new WorkCalendarSegment { PlantId = Plant, Date = date, Seq = 2, StartMinute = 780, EndMinute = 1020 });
            }
            db.ProductionBatches.Add(new ProductionBatch
            {
                BatchId = "SWIF-T", MrpRunId = "SWIF-MRP", MrpRunLineSeq = 1, ProductCode = "SWIF-P", Quantity = 1, Priority = 50,
                PlannedEndDate = Utc(At(3, 17)), PlantId = Plant, CreatedByRoleId = "1",
            });
            db.WorkOrders.Add(new WorkOrder
            {
                WorkOrderId = "SWIF-WO", ProductionBatchId = "SWIF-T", ProductCode = "SWIF-P", RoutingId = "SWIF-R", Quantity = 12,
                Status = WorkOrderStatus.Released, PlantId = Plant, CreatedByRoleId = "1",
                PlannedStartDate = Utc(Today), PlannedEndDate = Utc(At(3, 17)),
            });
            db.WorkOrderOperations.Add(new WorkOrderOperation
            {
                WorkOrderId = "SWIF-WO", OperationSeq = 10, OperationName = "OP10", WorkCenterId = Wc,
                TimeUnit = OperationTimeUnit.Hour, UnitTime = 1, BatchMode = OperationMode.WholeOrder, BatchQty = 1,
            });
            db.Dispatches.Add(new Dispatch
            {
                DispatchId = "SWIF-D10", WorkOrderId = "SWIF-WO", OperationSeq = 10, Quantity = 12, PlantId = Plant,
                CreatedByRoleId = "1", Status = DispatchStatus.Pending,
            });
            await db.SaveChangesAsync();
        }

        private static async Task PurgeAsync(ApplicationDbContext db)
        {
            await db.DeliveryWhatIfRuns.IgnoreQueryFilters().Where(r => r.PlantId == Plant).ExecuteDeleteAsync();
            await db.ScheduleRunLogs.IgnoreQueryFilters().Where(l => l.PlantId == Plant).ExecuteDeleteAsync();
            await db.ScheduleRunStates.IgnoreQueryFilters().Where(s => s.PlantId == Plant).ExecuteDeleteAsync();
            await db.Dispatches.IgnoreQueryFilters().Where(d => d.PlantId == Plant).ExecuteDeleteAsync();
            await db.WorkOrderOperations.IgnoreQueryFilters().Where(o => o.WorkOrderId == "SWIF-WO").ExecuteDeleteAsync();
            await db.WorkOrders.IgnoreQueryFilters().Where(w => w.PlantId == Plant).ExecuteDeleteAsync();
            await db.ProductionBatches.IgnoreQueryFilters().Where(b => b.PlantId == Plant).ExecuteDeleteAsync();
            await db.WorkCalendarSegments.IgnoreQueryFilters().Where(s => s.PlantId == Plant).ExecuteDeleteAsync();
            await db.WorkCalendars.IgnoreQueryFilters().Where(c => c.PlantId == Plant).ExecuteDeleteAsync();
        }
    }
}
