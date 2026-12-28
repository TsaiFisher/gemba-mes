using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Moq;
using SmartFactory.MES.Data;
using SmartFactory.MES.Modules.BAS.Models;
using SmartFactory.MES.Modules.BAS.Services;
using SmartFactory.MES.Modules.MFG.Models;
using SmartFactory.MES.Modules.MFG.Services;
using SmartFactory.MES.Services;
using Xunit;

namespace SmartFactory.MES.Tests.MFG;

/// <summary>
/// 交期試算第 3 步的執行流程（delivery-whatif-b3.md D5、§6）：紀錄內容、範圍、試算不寫入業務資料、
/// 保留期、過時判定、規則與凍結時界取本廠自動重排設定。
///
/// <para>情境：2026-06-15（週一）08:00；全廠平日 08–12、13–17，沒有加班。工作中心 WA 一台 A1。
/// 目標批 T 一道 4 小時工序。</para>
/// </summary>
public class DeliveryWhatIfServiceTests
{
    private const string PlantId = SchedulingEngineGoldenTests.PlantId;
    private static readonly DateTime Today = SchedulingEngineGoldenTests.Today;
    private static readonly DateOnly Mon = DateOnly.FromDateTime(Today);
    private static DateTime At(int day, int hour) => Today.Date.AddDays(day).AddHours(hour);

    private static DbContextOptions<ApplicationDbContext> NewDb() =>
        new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase($"whatif-svc-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;

    private static void Seed(ApplicationDbContext db, Dispatch? targetDispatch = null)
    {
        db.WorkCenters.Add(new WorkCenter { WorkCenterCode = "WA", WorkCenterName = "WA", PlantId = PlantId });
        db.WorkCenterMachines.Add(new WorkCenterMachine { WorkCenterCode = "WA", MachineCode = "A1", MachineStatus = MachineStatus.Available });
        for (int i = -1; i <= ScheduleFreshness.WindowDays + 5; i++)
        {
            var date = Mon.AddDays(i);
            if (date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) continue;
            db.Add(new WorkCalendarSegment { PlantId = PlantId, Date = date, Seq = 1, StartMinute = 480, EndMinute = 720 });
            db.Add(new WorkCalendarSegment { PlantId = PlantId, Date = date, Seq = 2, StartMinute = 780, EndMinute = 1020 });
            db.Add(new WorkCalendar { PlantId = PlantId, Date = date, TM_WKS = 8, TM_WKO = 0 });
        }
        db.ProductionBatches.Add(new ProductionBatch
        {
            BatchId = "T", MrpRunId = "M", ProductCode = "P", Quantity = 1, Priority = 50, PlannedEndDate = At(2, 17), PlantId = PlantId,
        });
        db.WorkOrders.Add(new WorkOrder
        {
            WorkOrderId = "T-W0", ProductionBatchId = "T", ProductCode = "P", RoutingId = "R", Quantity = 10,
            Status = WorkOrderStatus.Released, PlantId = PlantId, PlannedStartDate = Today, PlannedEndDate = At(2, 17),
            CreatedAt = Today.AddDays(-1),
        });
        db.WorkOrderOperations.Add(new WorkOrderOperation
        {
            WorkOrderId = "T-W0", OperationSeq = 10, OperationName = "OP10", WorkCenterId = "WA",
            TimeUnit = OperationTimeUnit.Hour, UnitTime = 0.4m, BatchMode = OperationMode.WholeOrder, BatchQty = 1,
        });
        db.Dispatches.Add(targetDispatch ?? new Dispatch
        {
            DispatchId = "T-W0-10", WorkOrderId = "T-W0", OperationSeq = 10, Quantity = 10, PlantId = PlantId,
            Status = DispatchStatus.Pending,
        });
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public ApplicationDbContext Db { get; }
        public DeliveryWhatIfService Svc { get; }
        public SchedulingEngine Engine { get; }
        public Fixture(ApplicationDbContext db, DeliveryWhatIfService svc, SchedulingEngine engine) { Db = db; Svc = svc; Engine = engine; }
        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }

    private static async Task<Fixture> OpenAsync(string? freezeHours = null, Dispatch? targetDispatch = null,
                                                 Action<ApplicationDbContext>? extra = null)
    {
        var db = new ApplicationDbContext(NewDb()) { CurrentPlantId = PlantId };
        Seed(db, targetDispatch);
        extra?.Invoke(db);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var param = new Mock<IPlantParamService>();
        param.Setup(s => s.GetAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync((string?)null);
        param.Setup(s => s.GetAsync(ProjectZSystemParamKeys.MfgStandbySchedulable, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync("false");
        param.Setup(s => s.GetAsync(ProjectZSystemParamKeys.MfgAutoScheduleFreezeHours, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync(freezeHours);
        var clock = new Mock<IDateTimeService>();
        clock.SetupGet(c => c.Now).Returns(Today);
        var engine = new SchedulingEngine(db, param.Object);
        return new Fixture(db, new DeliveryWhatIfService(db, engine, param.Object, clock.Object), engine);
    }

    private static DeliveryWhatIfCommand Cmd(DateTime due, string batch = "T", DeliveryWhatIfOptions? opt = null) =>
        new(PlantId, batch, due, opt ?? new DeliveryWhatIfOptions(), "u1");

    [Fact]
    public async Task 試算存一筆紀錄_預算由服務覆寫_JSON讀得回來()
    {
        await using var f = await OpenAsync();
        var outcome = await f.Svc.RunAsync(Cmd(At(0, 15), opt: new DeliveryWhatIfOptions(MaxEvaluations: 9999)));

        var run = await f.Db.DeliveryWhatIfRuns.AsNoTracking().SingleAsync();
        Assert.Equal(outcome.RunId, run.RunId);
        Assert.Equal(PlantId, run.PlantId);
        Assert.Equal("T", run.BatchId);
        Assert.Equal("u1", run.RunBy);
        Assert.Equal(nameof(ScheduleRule.Priority), run.Rule);   // 未設定自動重排規則＝Priority
        Assert.Null(run.FreezeHours);
        Assert.Equal(At(0, 15), run.DueBy);
        Assert.Equal(DateTimeKind.Utc, run.DueBy.Kind);
        // 08–12 正好 4 小時：工序 12:00 完工，15:00 交期達標
        Assert.Equal(At(0, 12), run.BaselineCompletion);
        Assert.True(run.BaselineMeetsDue);
        Assert.Equal(Mon, run.WindowFrom);

        var opt = JsonSerializer.Deserialize<DeliveryWhatIfOptions>(run.OptionsJson, DeliveryWhatIfService.Json)!;
        Assert.Equal(DeliveryWhatIfService.MaxEvaluations, opt.MaxEvaluations);
        Assert.Equal(DeliveryWhatIfService.MaxDuration, opt.MaxDuration);
        var result = JsonSerializer.Deserialize<DeliveryWhatIfResult>(run.ResultJson, DeliveryWhatIfService.Json)!;
        Assert.Equal(outcome.Result.Baseline.Completion, result.Baseline.Completion);
        Assert.Equal(outcome.Result.Baseline.CriticalPath.Count, result.Baseline.CriticalPath.Count);
        // 列舉存名稱（事後人工查核看得懂）：PriorityLever 不是數字
        Assert.Matches("\"PriorityLever\":\"[A-Za-z]+\"", run.ResultJson);
    }

    [Fact]
    public async Task 只接受本廠已存在的生產批_不存紀錄()
    {
        await using var f = await OpenAsync(extra: db => db.ProductionBatches.Add(new ProductionBatch
        {
            BatchId = "X", MrpRunId = "M", ProductCode = "P", Quantity = 1, PlannedEndDate = Today, PlantId = "OTHER",
        }));
        foreach (var batch in new[] { "NOPE", "X" })
        {
            var e = await Assert.ThrowsAsync<DeliveryWhatIfInputException>(() => f.Svc.RunAsync(Cmd(At(0, 15), batch)));
            Assert.Equal(DeliveryWhatIfInputException.BatchNotFound, e.Code);
        }
        Assert.Equal(0, await f.Db.DeliveryWhatIfRuns.IgnoreQueryFilters().CountAsync());
    }

    [Fact]
    public async Task 試算不寫入業務資料_派工日曆生產批排程狀態全部不變()
    {
        await using var f = await OpenAsync();
        async Task<string> Dump() => JsonSerializer.Serialize(new
        {
            D = await f.Db.Dispatches.IgnoreQueryFilters().AsNoTracking().OrderBy(x => x.DispatchId)
                .Select(x => new { x.DispatchId, x.Status, x.MachineCode, x.ScheduledStart, x.ScheduledEnd, x.IsMachineLocked, x.UpdatedAt }).ToListAsync(),
            C = await f.Db.WorkCalendars.IgnoreQueryFilters().AsNoTracking().OrderBy(x => x.Date).Select(x => new { x.Date, x.TM_WKO }).ToListAsync(),
            S = await f.Db.WorkCalendarSegments.IgnoreQueryFilters().CountAsync(),
            B = await f.Db.ProductionBatches.IgnoreQueryFilters().AsNoTracking().Select(x => new { x.BatchId, x.Priority, x.UpdatedAt }).ToListAsync(),
            W = await f.Db.WorkOrders.IgnoreQueryFilters().AsNoTracking().Select(x => new { x.WorkOrderId, x.Status, x.UpdatedAt }).ToListAsync(),
            R = await f.Db.ScheduleRunStates.CountAsync(),
            L = await f.Db.ScheduleRunLogs.CountAsync(),
        });
        var before = await Dump();
        // 交期逼到要動槓桿：方案會解鎖、加班、調優先序，但都只在快照上
        await f.Svc.RunAsync(Cmd(At(0, 9)));
        Assert.Equal(before, await Dump());
    }

    [Fact]
    public async Task 寫入時刪除本廠超過保留期的紀錄_別廠不動()
    {
        await using var f = await OpenAsync(extra: db =>
        {
            db.DeliveryWhatIfRuns.Add(new DeliveryWhatIfRun { PlantId = PlantId, BatchId = "OLD", Rule = "Priority", CreatedAt = DateTime.UtcNow.AddDays(-DeliveryWhatIfRun.RetentionDays - 1) });
            db.DeliveryWhatIfRuns.Add(new DeliveryWhatIfRun { PlantId = PlantId, BatchId = "KEEP", Rule = "Priority", CreatedAt = DateTime.UtcNow.AddDays(-DeliveryWhatIfRun.RetentionDays + 1) });
            db.DeliveryWhatIfRuns.Add(new DeliveryWhatIfRun { PlantId = "OTHER", BatchId = "OTHER", Rule = "Priority", CreatedAt = DateTime.UtcNow.AddDays(-400) });
        });
        await f.Svc.RunAsync(Cmd(At(0, 15)));
        var left = await f.Db.DeliveryWhatIfRuns.IgnoreQueryFilters().Select(r => r.BatchId).OrderBy(x => x).ToListAsync();
        Assert.Equal(new[] { "KEEP", "OTHER", "T" }, left);
    }

    [Fact]
    public async Task 之後排程輸入有異動或日曆變了_紀錄過時()
    {
        await using var f = await OpenAsync();
        var id = (await f.Svc.RunAsync(Cmd(At(0, 15)))).RunId;
        async Task<bool> Stale() => await f.Svc.IsStaleAsync(await f.Db.DeliveryWhatIfRuns.AsNoTracking().SingleAsync(r => r.RunId == id));

        Assert.False(await Stale());

        // 日曆改了（加班 → 時段重建）：指紋不同
        var seg = await f.Db.WorkCalendarSegments.IgnoreQueryFilters().FirstAsync(s => s.Date == Mon.AddDays(1) && s.Seq == 2);
        seg.EndMinute = 1080;
        await f.Db.SaveChangesAsync();
        Assert.True(await Stale());
        seg.EndMinute = 1020;
        await f.Db.SaveChangesAsync();
        Assert.False(await Stale());

        // 生產批在試算之後異動（優先序）。WSL 時鐘會回撥數秒，時間戳拉開一小時
        var batch = await f.Db.ProductionBatches.IgnoreQueryFilters().SingleAsync(b => b.BatchId == "T");
        batch.Priority = 1;
        batch.UpdatedAt = DateTime.UtcNow.AddHours(1);
        await f.Db.SaveChangesAsync();
        Assert.True(await Stale());
    }

    [Fact]
    public async Task 規則與凍結時界取本廠自動重排設定_時界內的已排派工保留原時段()
    {
        // T 已排在 A1 10:00–14:00；不用時界時重排會挪到 08:00 開工、12:00 完工
        static Dispatch Scheduled() => new()
        {
            DispatchId = "T-W0-10", WorkOrderId = "T-W0", OperationSeq = 10, Quantity = 10, PlantId = PlantId,
            Status = DispatchStatus.Scheduled, MachineCode = "A1", ScheduledStart = At(0, 10), ScheduledEnd = At(0, 14),
        };
        await using (var f = await OpenAsync(freezeHours: null, targetDispatch: Scheduled()))
            Assert.Equal(At(0, 12), (await f.Svc.RunAsync(Cmd(At(0, 17)))).Result.Baseline.Completion);

        await using (var f = await OpenAsync(freezeHours: "4", targetDispatch: Scheduled()))
        {
            var outcome = await f.Svc.RunAsync(Cmd(At(0, 17)));
            Assert.Equal(At(0, 14), outcome.Result.Baseline.Completion);
            Assert.Equal(4m, (await f.Db.DeliveryWhatIfRuns.AsNoTracking().SingleAsync()).FreezeHours);
        }
    }

    // ── 甘特預覽（第 3 步之三）──────────────────────────────────────────────

    /// <summary>競爭批 C：優先序 10、A1 上 8 小時，排在 T 前面（T 基準第 1 天 12:00 完工）。</summary>
    private static void Competitor(ApplicationDbContext db)
    {
        db.ProductionBatches.Add(new ProductionBatch
        {
            BatchId = "C", MrpRunId = "M", ProductCode = "P", Quantity = 1, Priority = 10, PlannedEndDate = At(5, 17), PlantId = PlantId,
        });
        db.WorkOrders.Add(new WorkOrder
        {
            WorkOrderId = "C-W0", ProductionBatchId = "C", ProductCode = "P", RoutingId = "R", Quantity = 10,
            Status = WorkOrderStatus.Released, PlantId = PlantId, PlannedStartDate = Today, PlannedEndDate = At(5, 17),
            CreatedAt = Today.AddDays(-1),
        });
        db.WorkOrderOperations.Add(new WorkOrderOperation
        {
            WorkOrderId = "C-W0", OperationSeq = 10, OperationName = "OP10", WorkCenterId = "WA",
            TimeUnit = OperationTimeUnit.Hour, UnitTime = 0.8m, BatchMode = OperationMode.WholeOrder, BatchQty = 1,
        });
        db.Dispatches.Add(new Dispatch
            { DispatchId = "C-W0-10", WorkOrderId = "C-W0", OperationSeq = 10, Quantity = 10, PlantId = PlantId, Status = DispatchStatus.Pending });
    }

    private static async Task<DeliveryWhatIfRun> RunWithPlansAsync(Fixture f)
    {
        var outcome = await f.Svc.RunAsync(Cmd(At(1, 10), opt: new DeliveryWhatIfOptions(AllowUnlock: false, MaxOvertimeMinutesPerDay: 120)));
        Assert.Equal(At(1, 12), outcome.Result.Baseline.Completion);
        return await f.Db.DeliveryWhatIfRuns.AsNoTracking().SingleAsync(r => r.RunId == outcome.RunId);
    }

    private static int PlanNo(DeliveryWhatIfRun run, WhatIfPlanKind kind)
    {
        var plans = JsonSerializer.Deserialize<DeliveryWhatIfResult>(run.ResultJson, DeliveryWhatIfService.Json)!.Plans;
        return plans.Select((p, i) => (p, i)).Single(x => x.p.Kind == kind).i + 1;
    }

    [Fact]
    public async Task 甘特預覽_重播方案_目標批受影響批與加班帶分類_不寫入任何資料()
    {
        await using var f = await OpenAsync(extra: Competitor);
        var run = await RunWithPlansAsync(f);

        // 0＝照目前排程：C 先做 08–17，T 第 1 天 08–12；沒有受影響的批，C 是「其他」
        var baseline = await f.Svc.PlanGanttAsync(run, 0);
        Assert.Equal(WhatIfGanttStatus.Ok, baseline.Status);
        Assert.Contains(baseline.Bars, b => b is { Category: WhatIfGanttCategory.Target, Resource: "A1", WorkCenter: "WA" } && b.Start == At(1, 8) && b.End == At(1, 12));
        Assert.All(baseline.Bars.Where(b => b.BatchId == "C"), b => Assert.Equal(WhatIfGanttCategory.Other, b.Category));

        // 加班方案：A1 第 0 天 17–19 加班帶；T 17–19 先做 2 小時、第 1 天 08–10 做完
        var ot = await f.Svc.PlanGanttAsync(run, PlanNo(run, WhatIfPlanKind.OvertimeOnly));
        Assert.Equal(WhatIfGanttStatus.Ok, ot.Status);
        var band = Assert.Single(ot.Bars, b => b.Category == WhatIfGanttCategory.Overtime);
        Assert.Equal(("A1", "WA", At(0, 17), At(0, 19)), (band.Resource!, band.WorkCenter!, band.Start, band.End));
        Assert.Equal(At(1, 10), ot.Bars.Where(b => b.Category == WhatIfGanttCategory.Target).Max(b => b.End));

        // 優先序方案：T 搶到前面，C 被延後＝受影響
        var pr = await f.Svc.PlanGanttAsync(run, PlanNo(run, WhatIfPlanKind.PriorityOnly));
        Assert.Equal(WhatIfGanttStatus.Ok, pr.Status);
        Assert.All(pr.Bars.Where(b => b.BatchId == "C"), b => Assert.Equal(WhatIfGanttCategory.Affected, b.Category));
        Assert.Contains(pr.Bars, b => b.Category == WhatIfGanttCategory.Target && b.Start == At(0, 8) && b.End == At(0, 12));

        // 唯讀：派工仍是待排、沒有時段
        var dispatches = await f.Db.Dispatches.IgnoreQueryFilters().AsNoTracking().ToListAsync();
        Assert.All(dispatches, d => Assert.Equal((DispatchStatus.Pending, (DateTime?)null, (string?)null), (d.Status, d.ScheduledStart, d.MachineCode)));
    }

    [Fact]
    public async Task 甘特預覽_沒有方案編號_舊紀錄_過時_重播對不上_都不畫()
    {
        await using var f = await OpenAsync(extra: Competitor);
        var run = await RunWithPlansAsync(f);
        var result = JsonSerializer.Deserialize<DeliveryWhatIfResult>(run.ResultJson, DeliveryWhatIfService.Json)!;

        Assert.Equal(WhatIfGanttStatus.NoPlan, (await f.Svc.PlanGanttAsync(run, -1)).Status);
        Assert.Equal(WhatIfGanttStatus.NoPlan, (await f.Svc.PlanGanttAsync(run, result.Plans.Count + 1)).Status);

        var legacy = new DeliveryWhatIfRun { RunId = run.RunId, PlantId = run.PlantId, BatchId = run.BatchId, Rule = run.Rule,
            DataAsOf = run.DataAsOf, WindowFrom = run.WindowFrom, WindowTo = run.WindowTo, CalendarFingerprint = run.CalendarFingerprint,
            ResultJson = JsonSerializer.Serialize(result with { Today = null }, DeliveryWhatIfService.Json) };
        Assert.Equal(WhatIfGanttStatus.Legacy, (await f.Svc.PlanGanttAsync(legacy, 0)).Status);

        var tampered = new DeliveryWhatIfRun { RunId = run.RunId, PlantId = run.PlantId, BatchId = run.BatchId, Rule = run.Rule,
            DataAsOf = run.DataAsOf, WindowFrom = run.WindowFrom, WindowTo = run.WindowTo, CalendarFingerprint = run.CalendarFingerprint,
            ResultJson = JsonSerializer.Serialize(result with { Baseline = result.Baseline with { Completion = At(1, 13) } }, DeliveryWhatIfService.Json) };
        Assert.Equal(WhatIfGanttStatus.Mismatch, (await f.Svc.PlanGanttAsync(tampered, 0)).Status);

        // 紀錄的排序規則讀不懂（日後改名）：不拿預設規則硬重播
        var badRule = new DeliveryWhatIfRun { RunId = run.RunId, PlantId = run.PlantId, BatchId = run.BatchId, Rule = "Renamed",
            DataAsOf = run.DataAsOf, WindowFrom = run.WindowFrom, WindowTo = run.WindowTo, CalendarFingerprint = run.CalendarFingerprint,
            ResultJson = run.ResultJson };
        Assert.Equal(WhatIfGanttStatus.Mismatch, (await f.Svc.PlanGanttAsync(badRule, 0)).Status);

        // 日曆時段變了＝過時
        var seg = await f.Db.WorkCalendarSegments.IgnoreQueryFilters().FirstAsync(x => x.Date == Mon && x.Seq == 2);
        seg.EndMinute = 1080;
        await f.Db.SaveChangesAsync();
        Assert.Equal(WhatIfGanttStatus.Stale, (await f.Svc.PlanGanttAsync(run, 0)).Status);
    }

    // ── 套用後比對（第 4 步，D6）────────────────────────────────────────────

    /// <summary>
    /// 試算紀錄的資料截至往前挪一小時：「試算之後重跑過排程」以兩邊的資料截至比先後，
    /// WSL 時鐘會回撥數秒，試算與排程在同一支測試裡緊接著跑時可能比反。
    /// </summary>
    private static DeliveryWhatIfRun Earlier(DeliveryWhatIfRun run)
    {
        run.DataAsOf = run.DataAsOf.AddHours(-1);
        return run;
    }

    private async Task RunScheduleAsync(Fixture f)
    {
        var r = await f.Engine.RunAsync(PlantId, ScheduleRule.Priority, Today, runBy: "whatif-compare");
        Assert.False(r.Busy);
        f.Db.ChangeTracker.Clear();
    }

    [Fact]
    public async Task 比對_優先序方案_改優先序並重跑排程後與方案一致_改之前未做且排程未重跑()
    {
        await using var f = await OpenAsync(extra: Competitor);
        var run = Earlier(await RunWithPlansAsync(f));
        var no = PlanNo(run, WhatIfPlanKind.PriorityOnly);
        var plan = JsonSerializer.Deserialize<DeliveryWhatIfResult>(run.ResultJson, DeliveryWhatIfService.Json)!.Plans[no - 1];

        // 剛試算完：排程沒重跑、優先序還是 50；目前完工仍是基準
        var before = await f.Svc.CompareAsync(run, no);
        Assert.Equal(WhatIfScheduleState.NotRerun, before.Schedule);
        var item = Assert.Single(before.Items);
        Assert.Equal((WhatIfApplyKind.Priority, WhatIfItemState.NotDone, 50), (item.Kind, item.State, item.CurrentPriority!.Value));
        Assert.Equal(WhatIfActualState.Unschedulable, before.Target!.Actual.State);   // 還沒排過：派工都是待排
        Assert.False(before.Consistent);

        // 照套用清單改優先序：排程變成過時（重跑前的排程沒有反映）
        await RunScheduleAsync(f);
        var batch = await f.Db.ProductionBatches.IgnoreQueryFilters().SingleAsync(b => b.BatchId == "T");
        batch.Priority = plan.Levers.Priority!.Value;
        batch.UpdatedAt = DateTime.UtcNow.AddHours(1);   // 異動時間晚於排程的資料截至（避開時鐘回撥）
        await f.Db.SaveChangesAsync();
        f.Db.ChangeTracker.Clear();
        var stale = await f.Svc.CompareAsync(run, no);
        Assert.Equal(WhatIfScheduleState.Stale, stale.Schedule);
        Assert.Equal(WhatIfItemState.Done, stale.Items.Single().State);

        // 重跑排程：完工與方案相同，C 被延後也與方案相同
        await RunScheduleAsync(f);
        var after = await f.Svc.CompareAsync(run, no);
        Assert.Equal(WhatIfScheduleState.Fresh, after.Schedule);
        Assert.True(after.Consistent);
        Assert.Equal(plan.Outcome.Completion, after.Target!.Actual.End);
        Assert.Equal("C", Assert.Single(after.Affected).BatchId);
        Assert.True(after.AllCheckableDone);
    }

    [Fact]
    public async Task 比對_加班方案_日曆排上加班並重跑後一致_方案記下加班時窗()
    {
        await using var f = await OpenAsync(extra: Competitor);
        var run = Earlier(await RunWithPlansAsync(f));
        var no = PlanNo(run, WhatIfPlanKind.OvertimeOnly);
        var plan = JsonSerializer.Deserialize<DeliveryWhatIfResult>(run.ResultJson, DeliveryWhatIfService.Json)!.Plans[no - 1];
        Assert.Equal(new[] { new OvertimeWindow("A1", Mon, At(0, 17), At(0, 19)) }, plan.OvertimeWindows);

        await RunScheduleAsync(f);   // 沒套用就重跑：完工是基準，不一致
        var notApplied = await f.Svc.CompareAsync(run, no);
        Assert.Equal(WhatIfScheduleState.Fresh, notApplied.Schedule);
        var ot = Assert.Single(notApplied.Items);
        Assert.Equal((WhatIfItemState.NotDone, At(0, 19), At(0, 17)), (ot.State, ot.OvertimeUntil!.Value, ot.CurrentDayEnd!.Value));
        Assert.False(notApplied.Consistent);
        Assert.Equal(TimeSpan.FromHours(2), notApplied.Target!.Difference);   // 基準 12:00 對方案 10:00

        // 照套用清單在 A1 週一加 2 小時（機台層時段，與工作日曆畫面重建的結果相同）
        f.Db.Add(new WorkCalendarSegment { PlantId = PlantId, MachineCode = "A1", WorkCenterId = "WA", Date = Mon, Seq = 1, StartMinute = 480, EndMinute = 720 });
        f.Db.Add(new WorkCalendarSegment { PlantId = PlantId, MachineCode = "A1", WorkCenterId = "WA", Date = Mon, Seq = 2, StartMinute = 780, EndMinute = 1140 });
        await f.Db.SaveChangesAsync();
        f.Db.ChangeTracker.Clear();
        Assert.Equal(WhatIfScheduleState.Stale, (await f.Svc.CompareAsync(run, no)).Schedule);   // 日曆指紋變了

        await RunScheduleAsync(f);
        var after = await f.Svc.CompareAsync(run, no);
        Assert.Equal(WhatIfScheduleState.Fresh, after.Schedule);
        Assert.Equal(WhatIfItemState.Done, after.Items.Single().State);
        Assert.True(after.Consistent);
        Assert.Equal(At(1, 10), after.Target!.Actual.End);
    }

    [Fact]
    public async Task 比對_方案編號不存在回NoPlan_比對不寫入任何資料()
    {
        await using var f = await OpenAsync(extra: Competitor);
        var run = await RunWithPlansAsync(f);
        var count = JsonSerializer.Deserialize<DeliveryWhatIfResult>(run.ResultJson, DeliveryWhatIfService.Json)!.Plans.Count;

        Assert.Equal(WhatIfCompareStatus.NoPlan, (await f.Svc.CompareAsync(run, 0)).Status);   // 0＝照目前排程，沒有方案可比
        Assert.Equal(WhatIfCompareStatus.NoPlan, (await f.Svc.CompareAsync(run, count + 1)).Status);

        await f.Svc.CompareAsync(run, 1);
        Assert.Empty(await f.Db.ScheduleRunStates.AsNoTracking().ToListAsync());
        Assert.Equal(1, await f.Db.DeliveryWhatIfRuns.CountAsync());
        Assert.All(await f.Db.Dispatches.IgnoreQueryFilters().AsNoTracking().ToListAsync(),
                   d => Assert.Equal((DispatchStatus.Pending, (DateTime?)null), (d.Status, d.ScheduledStart)));
    }

    /// <summary>
    /// 直接寫一筆試算紀錄（不經規劃器），檢查比對撈事實的口徑：已結派工、作廢工單不算；改派讀目前機台；
    /// 排程在試算之前跑過＝沒重跑，之後跑過且沒有新異動＝可比。
    /// </summary>
    [Fact]
    public async Task 比對_撈事實的口徑_已結派工與作廢工單不算_改派讀目前機台_排程先後()
    {
        await using var f = await OpenAsync(
            targetDispatch: new Dispatch
            {
                DispatchId = "T-W0-10", WorkOrderId = "T-W0", OperationSeq = 10, Quantity = 10, PlantId = PlantId,
                Status = DispatchStatus.Scheduled, MachineCode = "A1", IsMachineLocked = true,
                ScheduledStart = At(1, 8), ScheduledEnd = At(1, 12),
            },
            extra: db =>
            {
                // 同一批：另一張已投產工單只剩已結派工（時段更晚）；作廢工單留著一張待排派工
                db.WorkOrders.Add(new WorkOrder { WorkOrderId = "T-W8", ProductionBatchId = "T", ProductCode = "P", RoutingId = "R", Quantity = 1,
                    Status = WorkOrderStatus.Released, PlantId = PlantId, PlannedStartDate = Today, PlannedEndDate = At(9, 17), CreatedAt = Today.AddDays(-1) });
                db.Dispatches.Add(new Dispatch { DispatchId = "T-W8-10", WorkOrderId = "T-W8", OperationSeq = 10, Quantity = 1, PlantId = PlantId,
                    Status = DispatchStatus.Closed, MachineCode = "A1", ScheduledStart = At(9, 8), ScheduledEnd = At(9, 17) });
                db.WorkOrders.Add(new WorkOrder { WorkOrderId = "T-W9", ProductionBatchId = "T", ProductCode = "P", RoutingId = "R", Quantity = 1,
                    Status = WorkOrderStatus.Void, PlantId = PlantId, PlannedStartDate = Today, PlannedEndDate = At(9, 17), CreatedAt = Today.AddDays(-1) });
                db.Dispatches.Add(new Dispatch { DispatchId = "T-W9-10", WorkOrderId = "T-W9", OperationSeq = 10, Quantity = 1, PlantId = PlantId,
                    Status = DispatchStatus.Pending });
            });

        var plan = new WhatIfPlanResult(WhatIfPlanKind.UnlockOnly, new WhatIfLevers(Unlock: true),
            new BatchOutcome(At(1, 12), Array.Empty<CriticalStep>(), Array.Empty<CriticalStep>()), true, null,
            new[] { "T-W0-10" }, Array.Empty<AffectedBatch>(), new Dictionary<string, string?> { ["T-W0-10"] = "A1" });
        var result = new DeliveryWhatIfResult("T", At(2, 17), DateTime.UtcNow, 0,
            new BatchOutcome(At(2, 12), Array.Empty<CriticalStep>(), Array.Empty<CriticalStep>()), true,
            new[] { plan }, PriorityLeverState.Available, 1, true, Today);
        var asOf = DateTime.UtcNow.AddHours(-2);
        var run = new DeliveryWhatIfRun { RunId = 1, PlantId = PlantId, BatchId = "T", Rule = "Priority", DueBy = At(2, 17), DataAsOf = asOf,
            ResultJson = JsonSerializer.Serialize(result, DeliveryWhatIfService.Json) };

        // 試算者的資料權限看不到這些派工（建立角色不同）：比對與試算同口徑，資料權限不得套用（否則完工少算、改派讀不到）
        f.Db.CurrentRoleId = "R-OTHER";

        // 排程在試算之前跑過：沒重跑
        f.Db.ScheduleRunStates.Add(new ScheduleRunState { PlantId = PlantId, LastRunAt = asOf.AddHours(-1), DataAsOf = asOf.AddHours(-1) });
        await f.Db.SaveChangesAsync();
        f.Db.ChangeTracker.Clear();
        var before = await f.Svc.CompareAsync(run, 1);
        Assert.Equal(WhatIfScheduleState.NotRerun, before.Schedule);

        // 試算之後跑過、之後沒有新異動：可比；已結派工（09 日）與作廢工單的待排派工都不算
        var state = await f.Db.ScheduleRunStates.SingleAsync();
        state.DataAsOf = DateTime.UtcNow.AddHours(1);
        state.LastRunAt = state.DataAsOf;
        await f.Db.SaveChangesAsync();
        f.Db.ChangeTracker.Clear();
        var c = await f.Svc.CompareAsync(run, 1);
        Assert.Equal(WhatIfScheduleState.Fresh, c.Schedule);
        Assert.Equal(new WhatIfActual(WhatIfActualState.Scheduled, At(1, 12)), c.Target!.Actual);
        Assert.True(c.Consistent);
        var item = Assert.Single(c.Items);
        Assert.Equal((WhatIfApplyKind.Reassign, WhatIfItemState.Done, "A1"), (item.Kind, item.State, item.CurrentMachine));
    }
}
